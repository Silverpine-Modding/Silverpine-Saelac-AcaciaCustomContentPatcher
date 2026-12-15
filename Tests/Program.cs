using AcaciaCustomContentPatcher;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Runtime.Loader;

string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../Silverpine_Data/Managed/Assembly-CSharp.dll"));
const string editor = "GeneralCustomContentEditorUI", npc = "CustomContentDefinition_NPC";
int checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL " + label);
    Console.WriteLine("PASS " + label);
    checks++;
}

MethodDefinition Callback(ModuleDefinition m, bool save) =>
    m.GetType(editor).NestedTypes.SelectMany(t => t.Methods)
        .Single(f => f.HasBody && f.Parameters.Count == (save ? 0 : 2) &&
            f.Body.Instructions.Any(i => Equals(i.Operand, "Acacia")));
MethodDefinition Spawn(ModuleDefinition m) => m.GetType("CustomNPCManager").Methods.Single(f => f.Name == "SpawnInNPCs");
string Snapshot(ModuleDefinition m) => string.Join("\n", m.GetType(editor).NestedTypes
    .Concat(new[] { m.GetType(editor), m.GetType(npc), m.GetType("CustomNPCManager") })
    .SelectMany(t => t.Methods).Where(f => f.HasBody)
    .Select(f => f.FullName + "\n" + string.Join("\n", f.Body.Instructions)));

void Skips(string label, Action<ModuleDefinition> breakTarget)
{
    using var original = AssemblyDefinition.ReadAssembly(path);
    var m = original.MainModule;
    breakTarget(m);
    string before = Snapshot(m);
    Patcher.Patch(original);
    Check(before == Snapshot(m), label + " leaves all methods unchanged");
}

Check(Patcher.TargetDLLs.SequenceEqual(new[] { "Assembly-CSharp.dll" }), "only the game assembly is targeted");
using var game = AssemblyDefinition.ReadAssembly(path);
var module = game.MainModule;
var name = Callback(module, false);
var save = Callback(module, true);
var spawn = Spawn(module);
var refs = module.AssemblyReferences.Select(a => a.FullName).Order().ToArray();
var others = module.GetTypes().Where(t => t == module.GetType(editor) || t.DeclaringType == module.GetType(editor)
    || t == module.GetType(npc) || t == module.GetType("CustomNPCManager")).SelectMany(t => t.Methods)
    .Where(f => f.HasBody && f != name && f != save && f != spawn)
    .ToDictionary(f => f, f => string.Join("\n", f.Body.Instructions));
Patcher.Patch(game);
Check(others.All(p => p.Value == string.Join("\n", p.Key.Body.Instructions)), "unrelated methods unchanged");
Check(new[] { name, save }.All(f => !f.Body.Instructions.Any(i => Equals(i.Operand, "Acacia"))),
    "both Acacia comparisons removed");
Check(!name.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "GetValues" or "Take" or "Any" }),
    "no repeated enum or LINQ lookup");
Check(new[] { save, spawn }.All(m => m.Body.Instructions.Count(i =>
    i.Operand is MethodReference { Name: "AcaciaCustomContent_HasReplacementTraits" }) == 1),
    "save and load use the same trait rule");
string once = Snapshot(module);
Patcher.Patch(game);
Check(once == Snapshot(module), "second patch call is a no-op");
using var bytes = new MemoryStream();
game.Write(bytes);
bytes.Position = 0;
using var reread = AssemblyDefinition.ReadAssembly(bytes);
Check(refs.SequenceEqual(reread.MainModule.AssemblyReferences.Select(a => a.FullName).Order()),
    "no new runtime dependencies");
Check(reread.MainModule.GetType(npc).Methods.Single(m => m.Name == "AcaciaCustomContent_HasReplacementTraits")
    .Body.Instructions.Single(i => i.OpCode == OpCodes.Call).Operand is MethodReference blank &&
    blank.DeclaringType.Scope.Name == module.TypeSystem.String.Scope.Name && blank.Name == "IsNullOrWhiteSpace",
    "game core library retained");
var snapshot = Snapshot(reread.MainModule);
Patcher.Patch(reread);
Check(snapshot == Snapshot(reread.MainModule), "serialized patch is idempotent");

using (var altered = AssemblyDefinition.ReadAssembly(path))
{
    foreach (var callback in new[] { Callback(altered.MainModule, true), Callback(altered.MainModule, false) })
    {
        callback.DeclaringType.Name += "_renumbered";
        callback.Name += "_renumbered";
    }
    Patcher.Patch(altered);
    Check(altered.MainModule.GetType(editor).Methods.Any(f => f.Name == "AcaciaCustomContent_IsDefaultName"),
        "callback renumbering supported");
}

Skips("missing save restriction", m => Callback(m, true).Body.Instructions
    .Single(i => Equals(i.Operand, "Acacia")).Operand = "Other");
Skips("changed name condition", m => Callback(m, false).Body.Instructions
    .Single(i => Equals(i.Operand, "Acacia")).Next.Next.OpCode = OpCodes.Brfalse_S);
Skips("ambiguous name", m => Callback(m, false).Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Acacia")));
Skips("unrecognized assignment", m => Spawn(m).Body.Instructions
    .Single(i => i.Operand is FieldReference { Name: "personalityTraits" } && Equals(i.Next.Operand, ""))
    .Next.Operand = "-");
Skips("changed trait rule", m => Callback(m, true).Body.Instructions
    .Single(i => i.Operand is MethodReference { Name: "Split" }).Next.Next.OpCode = OpCodes.Ldc_I4_3);
Skips("foreign entry into lookup", m =>
{
    var code = Callback(m, false).Body.Instructions;
    code.Last(i => i.Operand is Instruction).Operand = code.Single(i => i.Operand is MethodReference { Name: "GetValues" });
});
Skips("truncated save callback", m => Callback(m, true).Body.Instructions.Clear());
Skips("ambiguous roster", m => m.GetType("NPCName").Fields.Single(f => f.Name == "Orson").Constant = 9);

// Execute the generated, dependency-free lookup in a small test class so a
// managed allocation counter works even when Unity's Mono counter returns zero.
using var probe = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("RosterProbe", new Version(1,0)),
    "RosterProbe", ModuleKind.Dll);
var probeType = new TypeDefinition("", "Probe", TypeAttributes.Public | TypeAttributes.Abstract |
    TypeAttributes.Sealed, probe.MainModule.TypeSystem.Object);
probe.MainModule.Types.Add(probeType);
var lookup = module.GetType(editor).Methods.Single(f => f.Name == "AcaciaCustomContent_IsDefaultName");
lookup.DeclaringType.Methods.Remove(lookup);
lookup.IsPublic = true;
lookup.ReturnType = probe.MainModule.TypeSystem.Boolean;
lookup.Parameters[0].ParameterType = probe.MainModule.TypeSystem.String;
foreach (var ins in lookup.Body.Instructions.Where(i => i.OpCode == OpCodes.Call))
    ins.Operand = probe.MainModule.ImportReference((MethodReference)ins.Operand);
probeType.Methods.Add(lookup);
using var image = new MemoryStream();
probe.Write(image);
image.Position = 0;
var test = AssemblyLoadContext.Default.LoadFromStream(image).GetType("Probe")!
    .GetMethod(lookup.Name)!.CreateDelegate<Func<string, bool>>();
var samples = module.GetType("NPCName").Fields.Where(f => f.HasConstant).Select(f => f.Name).ToArray();
Check(samples.All(s => test(s) == samples.Skip(1).Take(10).Contains(s)) && !test("acacia") && !test("Newcomer"),
    "generated name comparison matches the installed roster");
int count = 0;
long start = GC.GetAllocatedBytesForCurrentThread();
for (int pass = 0; pass < 1000; pass++)
    foreach (string s in samples) if (test(s)) count++;
long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
Check(count == 10000 && allocated == 0, $"{samples.Length * 1000} warmed name comparisons allocated {allocated} bytes");
Console.WriteLine($"All {checks} checks passed.");
