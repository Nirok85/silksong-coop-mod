using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.Hooks;

namespace SilksongCoop.Mod
{
    public partial class SilksongCoopPlugin
    {
        private const BindingFlags DeclaredMembers =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
            BindingFlags.Instance | BindingFlags.DeclaredOnly;

        public string? SessionBindingError { get; private set; } = "Game compatibility has not been checked.";
        public IReadOnlyDictionary<string, string> BindingFailures { get; private set; } =
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());
        internal bool ActionCuesAvailable => !BindingFailures.ContainsKey(GameBindingContract.ActionCues);

        private void InstallGameBindings()
        {
            var failures = new Dictionary<string, List<string>>();
            var pendingPatches = new List<(MethodInfo Method, GameMethodBinding Binding)>();
            var gameAssembly = typeof(PlayerData).Assembly;
            foreach (var binding in GameBindingContract.Methods)
            {
                try
                {
                    var declaringType = ResolveDeclaringType(gameAssembly, binding.Type);
                    var method = declaringType?.GetMethods(DeclaredMembers).SingleOrDefault(candidate =>
                        candidate.Name == binding.Name && candidate.IsStatic != binding.Instance &&
                        !candidate.IsGenericMethod && FormatMethod(candidate) == binding.Signature);
                    if (method == null)
                    {
                        AddFailure(binding.Feature, binding.Target);
                        continue;
                    }
                    if (binding.Patches.Length != 0)
                        pendingPatches.Add((method, binding));
                }
                catch (Exception ex)
                {
                    AddFailure(binding.Feature, $"{binding.Target} ({ex.Message})");
                }
            }

            foreach (var binding in GameBindingContract.Fields)
            {
                try
                {
                    var field = gameAssembly.GetType(binding.Type)?.GetField(binding.Name, DeclaredMembers);
                    if (field == null || field.IsStatic != binding.Static || FormatType(field.FieldType) != binding.FieldType ||
                        (binding.Persistent && field.IsNotSerialized))
                        AddFailure(binding.Feature, $"{binding.Type}.{binding.Name} ({binding.FieldType})");
                }
                catch (Exception ex)
                {
                    AddFailure(binding.Feature, $"{binding.Type}.{binding.Name} ({ex.Message})");
                }
            }

            var report = UpdateBindingReport();
            if (SessionBindingError == null && pendingPatches.Count > 0)
            {
                var harmony = _harmony = new Harmony(PluginGuid);
                foreach (var (method, binding) in pendingPatches)
                {
                    try
                    {
                        InstallBindingPatches(harmony, method, binding);
                    }
                    catch (Exception ex)
                    {
                        AddFailure(binding.Feature, $"{binding.Target} ({ex.Message})");
                    }
                }

                report = UpdateBindingReport();
                if (SessionBindingError != null)
                {
                    // Never leave partial Harmony hooks active when a required binding failed
                    // to patch; coordinators like ReviveCoordinator are not created in that state.
                    harmony.UnpatchSelf();
                    _harmony = null;
                }
            }

            foreach (var entry in report)
                Logger.LogWarning($"[Coop] {entry.Key} unavailable: {entry.Value}");

            void AddFailure(string feature, string target)
            {
                if (!failures.TryGetValue(feature, out var targets))
                    failures.Add(feature, targets = new List<string>());
                targets.Add(target);
            }

            Dictionary<string, string> UpdateBindingReport()
            {
                var currentReport = failures.ToDictionary(entry => entry.Key, entry => string.Join(", ", entry.Value));
                BindingFailures = new ReadOnlyDictionary<string, string>(currentReport);
                var required = currentReport.Where(entry => GameBindingContract.Required(entry.Key))
                    .Select(entry => $"{entry.Key} [{entry.Value}]").ToArray();
                SessionBindingError = required.Length == 0 ? null : $"Incompatible game bindings: {string.Join(" | ", required)}";
                return currentReport;
            }
        }

        private static void InstallBindingPatches(Harmony harmony, MethodInfo method, GameMethodBinding binding)
        {
            HarmonyMethod? prefix = null;
            HarmonyMethod? postfix = null;
            HarmonyMethod? finalizer = null;
            foreach (string name in binding.Patches)
            {
                int separator = name.IndexOf('.');
                var hookType = typeof(SilksongCoopPlugin).Assembly.GetType($"SilksongCoop.Mod.Hooks.{name.Substring(0, separator)}");
                var hook = hookType?.GetMethod(name.Substring(separator + 1), DeclaredMembers)
                    ?? throw new MissingMethodException(name);
                var patch = new HarmonyMethod(hook);
                if (hook.IsDefined(typeof(HarmonyPrefix))) prefix = patch;
                else if (hook.IsDefined(typeof(HarmonyPostfix))) postfix = patch;
                else if (hook.IsDefined(typeof(HarmonyFinalizer))) finalizer = patch;
                else throw new InvalidOperationException($"Patch {name} is missing its Harmony role.");
            }

            harmony.Patch(method, prefix: prefix, postfix: postfix, finalizer: finalizer);
            var installed = Harmony.GetPatchInfo(method);
            if ((prefix != null && installed?.Prefixes.Any(p => p.owner == PluginGuid && p.PatchMethod == prefix.method) != true) ||
                (postfix != null && installed?.Postfixes.Any(p => p.owner == PluginGuid && p.PatchMethod == postfix.method) != true) ||
                (finalizer != null && installed?.Finalizers.Any(p => p.owner == PluginGuid && p.PatchMethod == finalizer.method) != true))
                throw new InvalidOperationException("Harmony did not register all patches for this target.");
        }

        private static Type? ResolveDeclaringType(Assembly game, string name)
        {
            string definition = GameBindingContract.DeclaringDefinition(name);
            var type = game.GetType(definition);
            if (type == null || definition == name) return type;
            string argument = name.Substring(definition.Length + 1, name.Length - definition.Length - 2);
            return type.MakeGenericType(argument == "bool" ? typeof(bool) : typeof(int));
        }

        private static string FormatMethod(MethodInfo method) =>
            $"{FormatType(method.ReturnType)}({string.Join(",", method.GetParameters().Select(p => FormatType(p.ParameterType)))})";

        private static string FormatType(Type type)
        {
            if (type.IsByRef) return FormatType(type.GetElementType()!) + "&";
            if (!type.IsGenericType) return GameBindingContract.TypeName(type.FullName ?? type.Name);
            return $"{type.GetGenericTypeDefinition().FullName}<{string.Join(",", type.GetGenericArguments().Select(FormatType))}>";
        }
    }
}
