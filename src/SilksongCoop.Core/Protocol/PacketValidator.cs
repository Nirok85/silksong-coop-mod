using System;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.Protocol
{
    /// <summary>
    /// Validates packet field ranges to prevent malformed or malicious data from corrupting state.
    /// </summary>
    public static class PacketValidator
    {
        // Field range limits. Positions are in world units; the largest Silksong rooms are
        // well below 10,000 units, so this rejects poisoned coordinates while leaving room
        // for teleports and off-screen transitions. Velocity 1,000 units/s is far above the
        // fastest legitimate dash/dive and blocks a modified client from injecting physics
        // values that would destabilise Unity's solver.
        private const float MaxPositionValue = 10000f;
        private const float MaxVelocityValue = 1000f;

        /// <summary>
        /// Upper bounds for progression values received from a peer. A modified client
        /// could otherwise push arbitrary values into the partner's save file (the old
        /// validator accepted MaxHealth = 255). These ceilings sit far above anything the
        /// game legitimately produces, so honest sessions are unaffected.
        /// </summary>
        public const int MaxReasonableMaxHealth = 64;
        public const int MaxReasonableSilkSpools = 64;
        public const int MaxReasonableCurrency = 100_000_000;

        // Enemy HP is much larger than player HP (bosses reach thousands), but still finite.
        public const int MaxEnemyHp = 10_000_000;
        public const int MaxEnemyDamage = short.MaxValue;

        /// <summary>
        /// Upper bound for a persistent int item. These counters encode small game
        /// quantities (chests, caches, collectibles); an arbitrary int could corrupt state.
        /// </summary>
        public const int MaxPersistentIntValue = 1_000_000;

        /// <summary>
        /// Validates a TransformSync packet's field values.
        /// </summary>
        public static bool ValidateTransformSync(TransformSyncPacket packet)
        {
            // BUG-C2: reject NaN / Infinity — Math.Abs(NaN) > limit evaluates to false,
            // so a corrupted packet could poison the Transform matrix and break Unity's
            // 2D physics for the session.
            if (float.IsNaN(packet.PositionX) || float.IsInfinity(packet.PositionX) ||
                float.IsNaN(packet.PositionY) || float.IsInfinity(packet.PositionY) ||
                float.IsNaN(packet.VelocityX) || float.IsInfinity(packet.VelocityX) ||
                float.IsNaN(packet.VelocityY) || float.IsInfinity(packet.VelocityY))
            {
                return false;
            }

            // Validate position is within reasonable game bounds
            if (Math.Abs(packet.PositionX) > MaxPositionValue || Math.Abs(packet.PositionY) > MaxPositionValue)
            {
                return false;
            }

            // Validate velocity is within reasonable bounds
            if (Math.Abs(packet.VelocityX) > MaxVelocityValue || Math.Abs(packet.VelocityY) > MaxVelocityValue)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a VitalsSync packet's field values.
        /// </summary>
        public static bool ValidateVitalsSync(VitalsSyncPacket packet)
        {
            // Bounds are deliberately generous but finite: a malicious peer must not be
            // able to write MaxHealth = 255 (or any other absurd value) into our save.
            if (packet.MaxHealth < 1 || packet.MaxHealth > MaxReasonableMaxHealth)
            {
                return false;
            }

            if (packet.CurrentHealth > packet.MaxHealth)
            {
                return false;
            }

            if (packet.CurrentHealth > MaxReasonableMaxHealth)
            {
                return false;
            }

            if (packet.MaxSilkSpools > MaxReasonableSilkSpools)
            {
                return false;
            }

            // Protocol v12 carries raw silk capacity, with a native starting capacity of nine.
            int maxSilk = Math.Max(9, (int)packet.MaxSilkSpools);
            if (packet.CurrentSilk > maxSilk)
            {
                return false;
            }

            // Validate needle level is reasonable (0-4 upgrades)
            if (packet.NeedleUpgradeLevel > 4)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a CurrencySync packet's field values.
        /// </summary>
        public static bool ValidateCurrencySync(CurrencySyncPacket packet)
        {
            // Validate currency type is valid enum value
            if (packet.Currency != CurrencyType.Rosaries && packet.Currency != CurrencyType.ShellShards)
            {
                return false;
            }

            // Validate total wallet amount is non-negative and within a sane ceiling
            if (packet.TotalWalletAmount < 0 || packet.TotalWalletAmount > MaxReasonableCurrency)
            {
                return false;
            }

            // One transaction cannot move more than the maximum supported wallet balance.
            if (packet.DeltaAmount < -MaxReasonableCurrency || packet.DeltaAmount > MaxReasonableCurrency)
            {
                return false;
            }

            // A paired NaN denotes an unknown location. Other non-finite values are invalid.
            if (!float.IsNaN(packet.PickupX) || !float.IsNaN(packet.PickupY))
            {
                if (!(Math.Abs(packet.PickupX) <= MaxPositionValue &&
                      Math.Abs(packet.PickupY) <= MaxPositionValue))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a DeathLifecycle packet's field values.
        /// </summary>
        public static bool ValidateDeathLifecycle(DeathLifecyclePacket packet)
        {
            if (!IsDefined(packet.EventType))
                return false;

            if (float.IsNaN(packet.CoordinateX) || float.IsInfinity(packet.CoordinateX) ||
                float.IsNaN(packet.CoordinateY) || float.IsInfinity(packet.CoordinateY))
                return false;

            if (Math.Abs(packet.CoordinateX) > MaxPositionValue || Math.Abs(packet.CoordinateY) > MaxPositionValue)
                return false;

            if (packet.RemainingSeconds < 0f || float.IsNaN(packet.RemainingSeconds) || float.IsInfinity(packet.RemainingSeconds))
                return false;

            if (packet.EventType == DeathEventType.LifecycleSnapshot && packet.FallenPlayerIndex > 1) return false;
            if (packet.Epoch == 0)
                return false;

            return true;
        }

        /// <summary>
        /// Validates an ItemUnlock packet's field values.
        /// </summary>
        public static bool ValidateItemUnlock(ItemUnlockPacket packet)
        {
            if (string.IsNullOrWhiteSpace(packet.ItemId))
                return false;

            if (packet.ItemId.Length > 256)
                return false;

            if (!IsDefined(packet.Category))
                return false;

            if (packet.TransactionId == Guid.Empty)
                return false;

            return true;
        }

        /// <summary>
        /// Validates a SceneTransition packet's field values.
        /// </summary>
        public static bool ValidateSceneTransition(SceneTransitionPacket packet)
        {
            if (packet.TransitionPhase != 0 && packet.TransitionPhase != 1)
                return false;

            if (packet.TargetScene != null && packet.TargetScene.Length > 256)
                return false;

            if (packet.EntryGate != null && packet.EntryGate.Length > 256)
                return false;

            return true;
        }

        /// <summary>
        /// Validates an ActionTrigger packet's field values.
        /// </summary>
        public static bool ValidateActionTrigger(ActionTriggerPacket packet)
        {
            if (!IsDefined(packet.Action))
                return false;

            if (float.IsNaN(packet.OriginX) || float.IsInfinity(packet.OriginX) ||
                float.IsNaN(packet.OriginY) || float.IsInfinity(packet.OriginY) ||
                float.IsNaN(packet.DirectionX) || float.IsInfinity(packet.DirectionX) ||
                float.IsNaN(packet.DirectionY) || float.IsInfinity(packet.DirectionY))
                return false;

            if (Math.Abs(packet.OriginX) > MaxPositionValue || Math.Abs(packet.OriginY) > MaxPositionValue)
                return false;

            float directionLengthSquared = packet.DirectionX * packet.DirectionX +
                                           packet.DirectionY * packet.DirectionY;
            return Math.Abs(directionLengthSquared - 1f) <= 0.01f && packet.Parameter == 0;
        }

        /// <summary>
        /// Validates an EnemySync packet's field values.
        /// </summary>
        public static bool ValidateEnemySync(EnemySyncPacket packet)
        {
            if (packet.EnemyKey == 0)
                return false;

            if (!IsDefined(packet.EventType))
                return false;

            if (packet.Hp < 0 || packet.Hp > MaxEnemyHp)
                return false;

            if (packet.EventType == EnemySyncEventType.Death && packet.Hp != 0)
                return false;

            if (packet.Damage < 0 || packet.Damage > MaxEnemyDamage)
                return false;

            if (float.IsNaN(packet.PositionX) || float.IsInfinity(packet.PositionX) ||
                float.IsNaN(packet.PositionY) || float.IsInfinity(packet.PositionY))
                return false;

            if (Math.Abs(packet.PositionX) > MaxPositionValue || Math.Abs(packet.PositionY) > MaxPositionValue)
                return false;

            // AttackTypes is a game enum; cap the raw byte so a malicious peer cannot index
            // outside the small expected range.
            if (packet.AttackType > 64)
                return false;

            return true;
        }

        /// <summary>
        /// Validates an EnemySnapshot packet's field values.
        /// </summary>
        public static bool ValidateEnemySnapshot(EnemySnapshotPacket packet)
        {
            if (packet.Entries == null)
                return packet.Count == 0;

            if (packet.Count < 0 || packet.Count > EnemySnapshotPacket.MaxEntries || packet.Count > packet.Entries.Length)
                return false;

            for (int i = 0; i < packet.Count; i++)
            {
                var entry = packet.Entries[i];
                if (entry.EnemyKey == 0)
                    return false;

                if (entry.Hp < 0 || entry.Hp > MaxEnemyHp)
                    return false;

                if ((entry.Flags & ~EnemySnapshotEntry.FlagDead) != 0)
                    return false;

                if (float.IsNaN(entry.PositionX) || float.IsInfinity(entry.PositionX) ||
                    float.IsNaN(entry.PositionY) || float.IsInfinity(entry.PositionY))
                    return false;

                if (Math.Abs(entry.PositionX) > MaxPositionValue || Math.Abs(entry.PositionY) > MaxPositionValue)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a WorldEvent packet's field values.
        /// </summary>
        public static bool ValidateWorldEvent(WorldEventPacket packet)
        {
            if (packet.ObjectKey == 0 || string.IsNullOrWhiteSpace(packet.OriginScene) ||
                packet.OriginScene.Length > 256 || System.Text.Encoding.UTF8.GetByteCount(packet.OriginScene) > 400)
                return false;

            if (!IsDefined(packet.EventType))
                return false;

            if (float.IsNaN(packet.PositionX) || float.IsInfinity(packet.PositionX) ||
                float.IsNaN(packet.PositionY) || float.IsInfinity(packet.PositionY))
                return false;

            if (Math.Abs(packet.PositionX) > MaxPositionValue || Math.Abs(packet.PositionY) > MaxPositionValue)
                return false;

            // Revision/origin are transport-provided; bounds are generous to avoid breaking
            // future extensions, but we still reject clearly impossible values.
            if (packet.OriginPeerId == 0)
                return false;

            return true;
        }

        /// <summary>
        /// Validates a PersistentState packet's field values.
        /// </summary>
        public static bool ValidatePersistentState(PersistentStatePacket packet)
        {
            if (packet.ItemKey == 0)
                return false;

            if (!IsDefined(packet.ValueType))
                return false;

            if (packet.ValueType == PersistentValueType.Bool && packet.Value != 0 && packet.Value != 1)
                return false;

            if (packet.ValueType == PersistentValueType.Int &&
                (packet.Value < -MaxPersistentIntValue || packet.Value > MaxPersistentIntValue))
                return false;

            if (packet.OriginPeerId == 0)
                return false;

            return true;
        }

        /// <summary>
        /// Validates a BenchCheckpointSync packet's field values.
        /// </summary>
        public static bool ValidateBenchCheckpoint(BenchCheckpointSyncPacket packet)
        {
            if (string.IsNullOrWhiteSpace(packet.SceneName) || packet.SceneName.Length > 256)
                return false;

            if (string.IsNullOrWhiteSpace(packet.RespawnMarker) || packet.RespawnMarker.Length > 256)
                return false;

            if (packet.SpawnType < 0 || packet.SpawnType > 2)
                return false;

            return true;
        }

        /// <summary>
        /// Validates a quest-state packet. Only the conservative quest allowlist may be
        /// applied, so a modified client cannot use this packet to write arbitrary
        /// PlayerData fields.
        /// </summary>
        public static bool ValidateQuestState(QuestStatePacket packet)
        {
            if (packet.Count < 0 || packet.Count > QuestStatePacket.MaxEntries) return false;
            if (packet.Entries == null || packet.Entries.Length < packet.Count) return false;

            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < packet.Count; i++)
            {
                var entry = packet.Entries[i];
                if (entry.Key == null || entry.Key.Length == 0 ||
                    entry.Key.Length > QuestFlagFilter.MaxKeyLength ||
                    !QuestFlagFilter.IsQuestRelated(entry.Key))
                {
                    return false;
                }

                if (entry.Kind != QuestFlagKind.Bool && entry.Kind != QuestFlagKind.Int)
                    return false;

                if (entry.Kind == QuestFlagKind.Int &&
                    (entry.IntValue < -1_000_000 || entry.IntValue > 1_000_000))
                {
                    return false;
                }

                if (!seen.Add(entry.Key)) return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a CatchUpComplete marker: the token must identify a real save
        /// instance, otherwise the marker carries no verifiable session binding.
        /// </summary>
        public static bool ValidateCatchUpComplete(CatchUpCompletePacket packet)
        {
            return packet.SaveInstance != Guid.Empty;
        }

        // Explicit switches replace Enum.IsDefined on the per-packet path: the reflection
        // overload boxes the value and is measurably slower on Mono. Add new enum members
        // here as well as in their enum declaration.
        private static bool IsDefined(DeathEventType value) => value switch
        {
            DeathEventType.SoloDeathOccurred => true,
            DeathEventType.SpectatorCountdownSync => true,
            DeathEventType.PartnerReviveTrigger => true,
            DeathEventType.TeamWipeOccurred => true,
            DeathEventType.BenchCheckpointUpdate => true,
            DeathEventType.SoloBenchRespawn => true,
            DeathEventType.LifecycleSnapshot => true,
            DeathEventType.EpochSync => true,
            _ => false
        };

        private static bool IsDefined(ItemCategory value) => value switch
        {
            ItemCategory.Crest => true,
            ItemCategory.Tool => true,
            ItemCategory.Ability => true,
            ItemCategory.KeyItem => true,
            _ => false
        };

        private static bool IsDefined(ActionType value) => value switch
        {
            ActionType.SlashNormal => true,
            ActionType.SlashUp => true,
            ActionType.SlashDown => true,
            ActionType.HarpoonDash => true,
            ActionType.NeedleThrow => true,
            ActionType.ThreadBindStart => true,
            ActionType.ThreadBindComplete => true,
            ActionType.ToolDeploy => true,
            ActionType.Jump => true,
            ActionType.AirDash => true,
            ActionType.WallJump => true,
            _ => false
        };

        private static bool IsDefined(EnemySyncEventType value) => value switch
        {
            EnemySyncEventType.Hit => true,
            EnemySyncEventType.Death => true,
            _ => false
        };

        private static bool IsDefined(WorldEventType value) => value switch
        {
            WorldEventType.BreakableBroken => true,
            WorldEventType.GateOpened => true,
            _ => false
        };

        private static bool IsDefined(PersistentValueType value) => value switch
        {
            PersistentValueType.Bool => true,
            PersistentValueType.Int => true,
            _ => false
        };
}
}
