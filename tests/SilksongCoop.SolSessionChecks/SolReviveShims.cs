using System.Collections;
using SilksongCoop.Core.Networking;
using SilksongCoop.Mod.Hooks;
using UnityEngine;

namespace UnityEngine
{
    public sealed class Coroutine(IEnumerator steps)
    {
        public IEnumerator Steps { get; } = steps;
    }

    public class MonoBehaviour
    {
        private readonly List<Coroutine> _pending = new();

        public Coroutine StartCoroutine(IEnumerator steps)
        {
            var routine = new Coroutine(steps);
            if (steps.MoveNext()) _pending.Add(routine);
            return routine;
        }

        public void StopCoroutine(Coroutine routine)
        {
            _pending.Remove(routine);
            (routine.Steps as IDisposable)?.Dispose();
        }

        public void Step()
        {
            foreach (var routine in _pending.ToArray())
                if (!routine.Steps.MoveNext()) _pending.Remove(routine);
        }
    }

    public static class Time
    {
        public static float unscaledTime => 0f;
        public static float unscaledDeltaTime => 0.1f;
    }

    public record struct Vector2(float x, float y)
    {
        public static Vector2 zero => default;
    }

    public record struct Vector3(float x, float y, float z)
    {
        public static Vector3 zero => default;
    }

    public sealed class Collider2D { public bool enabled = true; }
    public sealed class Renderer { public bool enabled = true; }
    public sealed class Rigidbody2D { public Vector2 linearVelocity; }
    public sealed class Transform { public Vector3 position; }

    public sealed class GameObject
    {
        public Collider2D Collider { get; } = new();
        public Renderer Renderer { get; } = new();

        public T[] GetComponentsInChildren<T>() => new object[] { Collider, Renderer }.OfType<T>().ToArray();
    }
}

namespace BepInEx.Configuration
{
    public sealed class ConfigEntry<T>(T value)
    {
        public T Value { get; set; } = value;
    }
}

namespace HarmonyLib
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class HarmonyPatch : Attribute
    {
        public HarmonyPatch() { }
        public HarmonyPatch(Type type, string name, Type[]? parameters = null) { }
    }

    public sealed class HarmonyPrefix : Attribute { }
    public sealed class HarmonyPostfix : Attribute { }
}

namespace SilksongCoop.Mod.Clones
{
    public sealed class RemoteHornetSpawner
    {
        public bool InSameScene { get; set; } = true;
        public bool IsRemoteInSameScene(NetworkPeerId peer) => InSameScene;
        public bool TryGetRemotePosition(NetworkPeerId peer, out float x, out float y)
        {
            x = 0f;
            y = 0f;
            return InSameScene;
        }
    }
}

namespace SilksongCoop.Mod.UI
{
    public sealed class CoopMenuUI
    {
        public void SetStatusMessage(string message) { }
    }
}

public static class GlobalEnums
{
    public enum DamageMode { FULL_DAMAGE, HAZARD_ONLY }
    public enum ActorStates { idle }
}

public sealed class HeroController
{
    public static HeroController? instance;
    public GameObject gameObject { get; } = new();
    public Transform transform { get; } = new();
    public HeroState cState { get; } = new();
    public GlobalEnums.ActorStates hero_state;
    public HeroBox? heroBox => null;
    public bool Gravity { get; private set; } = true;
    public bool Control { get; private set; } = true;
    public GlobalEnums.DamageMode DamageMode { get; private set; }

    public T? GetComponent<T>() where T : class => null;
    public void AffectedByGravity(bool enabled) => Gravity = enabled;
    public void RelinquishControl() => Control = false;
    public void RegainControl(bool allowInput) => Control = allowInput;
    public bool CanInput() => Control && !cState.dead;
    public void StartAnimationControlToIdle() { }
    public void MaxHealthKeepBlue() => PlayerData.instance!.health = PlayerData.instance.maxHealth;
    public void SetDamageMode(GlobalEnums.DamageMode mode) => DamageMode = mode;

    public sealed class HeroState
    {
        public bool dead;
        public bool hazardDeath;
        public bool recoiling;
        public bool invulnerable;
    }

    public sealed class HeroBox { public void HeroBoxNormal() { } }
}

public sealed class GameManager : MonoBehaviour
{
    public static GameManager? instance;
    public TestCamera cameraCtrl { get; } = new();
    public int BenchLoads { get; private set; }
    public bool IsInSceneTransition { get; private set; }
    public bool RespawningHero => IsInSceneTransition;

    public IEnumerator PlayerDead(float waitTime)
    {
        IEnumerator result = null!;
        bool original = DeathHooks.PrefixPlayerDead(this, waitTime, ref result);
        if (original) result = LoadBench();
        DeathHooks.PostfixPlayerDead(this, original, ref result);
        return result;
    }

    private IEnumerator LoadBench()
    {
        yield return null;
        BenchLoads++;
        IsInSceneTransition = true;
    }

    public void FinishLoading()
    {
        IsInSceneTransition = false;
        HeroController.instance!.cState.dead = false;
        HeroController.instance.RegainControl(true);
    }

    public sealed class TestCamera
    {
        public Target camTarget { get; } = new();
        public void PositionToHero(bool forceDirect) { }
    }

    public sealed class Target
    {
        public Transform transform { get; } = new();
        public bool Free { get; private set; }
        public void StartFreeMode(bool ignore) => Free = true;
        public void EndFreeMode() => Free = false;
    }
}

public sealed class PlayerData
{
    public static PlayerData? instance;
    public int health = 5;
    public int maxHealth = 5;
    public int prevHealth;
    public int healthBlue;
    public void SetBenchRespawn(string marker, string scene, int spawnType, bool facingRight) { }
    public void SetBenchRespawn(string marker, string scene, bool facingRight) { }
}

public sealed class InvulnerablePulse
{
    public void StartInvulnerablePulse() { }
    public void StopInvulnerablePulse() { }
}

public enum EventRegisterEvents { HeroHealed, HealthUpdate }
public static class EventRegister { public static void SendEvent(EventRegisterEvents value) { } }
