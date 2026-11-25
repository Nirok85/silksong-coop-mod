using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using SilksongCoop.Mod.Hooks;

if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
{
    Console.Error.WriteLine("Usage: SilksongCoop.BindingCheck <game Managed directory>");
    return 2;
}

string assemblyPath = Directory.Exists(args[0])
    ? Path.Combine(args[0], "Assembly-CSharp.dll")
    : args[0];

if (!File.Exists(assemblyPath) || !Path.GetFileName(assemblyPath).Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Assembly-CSharp.dll not found in '{args[0]}'.");
    return 1;
}

using var stream = File.OpenRead(assemblyPath);
using var pe = new PEReader(stream);
var metadata = pe.GetMetadataReader();
var types = new GameSignatureNames();
var definitions = metadata.TypeDefinitions
    .ToDictionary(handle => types.GetTypeFromDefinition(metadata, handle, 0), metadata.GetTypeDefinition);
var failures = new List<(string Feature, string Target)>();

foreach (var binding in GameBindingContract.Methods)
{
    if (!definitions.TryGetValue(GameBindingContract.DeclaringDefinition(binding.Type), out var type) ||
        !type.GetMethods().Select(metadata.GetMethodDefinition).Any(method => Matches(method, binding)))
        failures.Add((binding.Feature, binding.Target));
}

foreach (var binding in GameBindingContract.Fields)
{
    if (!definitions.TryGetValue(binding.Type, out var type) ||
        !type.GetFields().Select(metadata.GetFieldDefinition).Any(field =>
            metadata.GetString(field.Name) == binding.Name &&
            ((field.Attributes & FieldAttributes.Static) != 0) == binding.Static &&
            (!binding.Persistent || ((int)field.Attributes & 0x80) == 0) &&
            field.DecodeSignature(types, null) == binding.FieldType))
        failures.Add((binding.Feature, $"{binding.Type}.{binding.Name} ({binding.FieldType})"));
}

foreach (var feature in failures.GroupBy(failure => failure.Feature))
{
    string severity = GameBindingContract.Required(feature.Key) ? "Missing or incompatible" : "Optional unavailable";
    Console.Error.WriteLine($"{severity} [{feature.Key}]: {string.Join(", ", feature.Select(failure => failure.Target))}");
}

if (failures.Any(failure => GameBindingContract.Required(failure.Feature))) return 1;
Console.WriteLine($"Verified {GameBindingContract.Methods.Length - failures.Count} game method bindings and {GameBindingContract.Fields.Length} fields.");
return 0;

bool Matches(MethodDefinition method, GameMethodBinding binding)
{
    if (metadata.GetString(method.Name) != binding.Name) return false;
    var signature = method.DecodeSignature(types, null);
    return signature.GenericParameterCount == 0 && signature.Header.IsInstance == binding.Instance &&
        $"{signature.ReturnType}({string.Join(",", signature.ParameterTypes)})" == binding.Signature;
}
