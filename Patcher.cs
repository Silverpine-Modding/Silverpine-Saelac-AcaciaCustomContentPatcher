using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace AcaciaCustomContentPatcher;

public static class Patcher
{
    public static IEnumerable<string> TargetDLLs { get; } = new[] { "Assembly-CSharp.dll" };

    private const string Npc = "CustomContentDefinition_NPC";
    private const string TraitCheck = "AcaciaCustomContent_HasReplacementTraits";
    private const string NameCheck = "AcaciaCustomContent_IsDefaultName";

    public static void Patch(AssemblyDefinition assembly)
    {
        // Throwing from a BepInEx 5 preloader can discard other mods' edits too.
        // Resolve and validate every site before changing the shared assembly.
        try
        {
            var module = assembly.MainModule;
            var editor = module.GetType("GeneralCustomContentEditorUI");
            var definition = module.GetType(Npc);
            Require(editor != null && definition != null, "Missing editor or NPC definition.");
            bool traitsInstalled = definition.Methods.Any(m => m.Name == TraitCheck);
            bool namesInstalled = editor.Methods.Any(m => m.Name == NameCheck);
            Require(traitsInstalled == namesInstalled, "Conflicting helper method.");
            if (traitsInstalled) return;

            // Follow the delegates actually registered for these controls. The
            // compiler-generated display class and lambda numbers are unstable.
            var bindings = editor.Methods.Single(m => m.Name == "EditCustomContentDefinition").Body.Instructions;
            var name = Callback(bindings, "Name", "ListUIItem_SmallInputField", 2);
            var save = Callback(bindings, "Save", "ListUIItem_Generic", 0);
            var spawn = module.GetType("CustomNPCManager").Methods.Single(m => m.Name == "SpawnInNPCs");
            var nameGate = Restriction(name, true);
            var saveGate = Restriction(save, false);
            var saveTraits = TraitTest(save, true);
            var loadTraits = TraitTest(spawn, false);
            var traits = definition.Fields.Single(f => f.Name == "personalityTraits" &&
                f.FieldType.MetadataType == MetadataType.String && !f.IsStatic);
            var checkTraits = MakeTraitCheck(module, traits);
            var checkName = MakeNameCheck(module, name, out var lookup, out var any);
            CheckEntryPoints(name, (nameGate, 2), (lookup, 10));
            CheckEntryPoints(save, (saveGate, 2), (saveTraits, 3));
            CheckEntryPoints(spawn, (loadTraits, 3));

            definition.Methods.Add(checkTraits);
            editor.Methods.Add(checkName);
            InstallTraitTest(saveTraits, checkTraits);
            InstallTraitTest(loadTraits, checkTraits);
            // Keep the original branch targets, including the refresh path
            // when switching between a default NPC and a new one.
            DisableComparison(saveGate);
            DisableComparison(nameGate);
            Change(lookup, OpCodes.Ldarg_2);
            Change(lookup.Next, OpCodes.Call, checkName);
            for (var i = lookup.Next.Next; i != any.Next; i = i.Next) Change(i, OpCodes.Nop);
        }
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            Console.WriteLine("[AcaciaCustomContentPatcher] Skipped incompatible editor: " + e.Message);
        }
    }

    // Rewriting instructions in place preserves labels and can only shorten
    // these blocks. A jump into their middle would bypass the new stack setup.
    private static void CheckEntryPoints(MethodDefinition method, params (Instruction start, int length)[] edits)
    {
        var interior = new HashSet<Instruction>();
        foreach (var (start, length) in edits)
        {
            var i = start;
            for (int n = 1; n < length; n++) interior.Add(i = i.Next);
        }
        foreach (var i in method.Body.Instructions)
        {
            if ((i.Operand is Instruction branch && interior.Contains(branch)) ||
                (i.Operand is Instruction[] cases && cases.Any(interior.Contains)))
                throw new InvalidOperationException("Branch enters a replacement block in " + method.Name);
        }
        foreach (var handler in method.Body.ExceptionHandlers)
            Require(!interior.Contains(handler.TryStart) && !interior.Contains(handler.TryEnd) &&
                !interior.Contains(handler.HandlerStart) && !interior.Contains(handler.HandlerEnd) &&
                !interior.Contains(handler.FilterStart), "Exception boundary crosses a replacement block.");
    }

    private static MethodDefinition Callback(IList<Instruction> bindings, string label, string row, int parameters)
    {
        var start = bindings.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == label);
        var target = start.Next;
        while (target != null && target.OpCode != OpCodes.Ldftn &&
               target.OpCode != OpCodes.Newobj &&
               !(target.OpCode == OpCodes.Ldstr && !Equals(target.Operand, ""))) target = target.Next;
        var callback = target?.Operand as MethodDefinition;
        Require(target?.OpCode == OpCodes.Ldftn && callback != null && callback.HasBody && callback.HasThis &&
            callback.DeclaringType.DeclaringType?.FullName == "GeneralCustomContentEditorUI" &&
            callback.Parameters.Count == parameters && callback.ReturnType.MetadataType == MetadataType.Void &&
            target.Next?.OpCode == OpCodes.Newobj && target.Next.Next?.OpCode == OpCodes.Newobj &&
            target.Next.Next.Operand is MethodReference ctor && ctor.DeclaringType.FullName == row,
            "Unexpected " + label + " binding.");
        return callback;
    }

    private static Instruction Restriction(MethodDefinition method, bool name)
    {
        var literal = method.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Acacia");
        var code = method.Body.Instructions;
        int k = code.IndexOf(literal);
        var branch = code[k + 2];
        Require(Calls(code[k + 1], "System.String", "op_Equality") &&
            code[k - 1].OpCode == OpCodes.Ldfld &&
            code[k - 1].Operand is FieldReference field && field.FieldType.MetadataType == MetadataType.String,
            "Unrecognized Acacia comparison.");
        if (name)
        {
            Require(branch.OpCode.Code is Code.Brtrue or Code.Brtrue_S &&
                Calls(code[k + 5], "UtilityFunctions", "IsStringPronoun") &&
                code[k + 4].Operand == code[k - 1].Operand &&
                branch.Operand == code[k + 7], "Unexpected name color check.");
        }
        else
        {
            Require(branch.OpCode.Code is Code.Brfalse or Code.Brfalse_S &&
                Field(code[k - 1], "CustomContentDefinition", "customContentName") &&
                code[k + 5].OpCode == OpCodes.Ldstr &&
                (string)code[k + 5].Operand == "Can't modify this NPC." &&
                Calls(code[k + 7], "GeneralCustomContentEditorUI", "DisplayMessage") &&
                code[k + 8].OpCode == OpCodes.Ret &&
                branch.Operand == code[k + 9], "Unexpected save rejection.");
        }
        return literal;
    }

    private static void DisableComparison(Instruction literal)
    {
        // Consume the loaded name and put false on the evaluation stack.
        Change(literal, OpCodes.Pop);
        Change(literal.Next, OpCodes.Ldc_I4_0);
    }

    private static Instruction TraitTest(MethodDefinition method, bool saving)
    {
        var code = method.Body.Instructions;
        var read = code.Single(i => Field(i, Npc, "personalityTraits") &&
            i.Next.OpCode == OpCodes.Ldstr && (string)i.Next.Operand == "" &&
            Calls(i.Next.Next, "System.String", "op_Inequality"));
        int index = code.IndexOf(read);
        var skip = code[index + 3];
        Require(skip.OpCode.Code is Code.Brfalse or Code.Brfalse_S &&
            read.Previous.OpCode == OpCodes.Ldfld && read.Previous.Operand is FieldReference owner &&
            owner.FieldType.FullName == Npc, "Unexpected personality test.");
        if (saving)
        {
            Require(Field(code[index - 4], Npc, "overrideExisting") &&
                code[index - 3].OpCode.Code is Code.Brfalse or Code.Brfalse_S &&
                code[index - 3].Operand == code[index + 4] &&
                Field(code[index + 6], Npc, "personalityTraits") &&
                Calls(code[index + 9], "System.String", "Split") &&
                code[index + 11].OpCode == OpCodes.Ldc_I4_2 &&
                code[index + 12].OpCode.Code is Code.Bge or Code.Bge_S &&
                code[index + 12].Operand == skip.Operand, "Unrecognized override validation.");
        }
        else
        {
            Require(Field(code[index + 7], Npc, "personalityTraits") &&
                code[index + 8].OpCode == OpCodes.Stfld &&
                code[index + 8].Operand is FieldReference f && f.DeclaringType.FullName == "NeuralNPC" &&
                f.Name == "personalityTraits" && code[index + 9] == skip.Operand,
                "Unrecognized override assignment.");
        }
        return read;
    }

    private static void InstallTraitTest(Instruction read, MethodDefinition check)
    {
        Change(read, OpCodes.Call, check);
        Change(read.Next, OpCodes.Nop);
        Change(read.Next.Next, OpCodes.Nop);
    }

    // Both callers already have the definition on the stack. Normalize only
    // overrides. Keep the original Split/count validation for actual traits.
    private static MethodDefinition MakeTraitCheck(ModuleDefinition module, FieldDefinition traits)
    {
        var types = module.TypeSystem;
        var method = new MethodDefinition(TraitCheck, MethodAttributes.Assembly | MethodAttributes.HideBySig,
            types.Boolean);
        var blank = new MethodReference("IsNullOrWhiteSpace", types.Boolean, types.String);
        blank.Parameters.Add(new ParameterDefinition(types.String));
        var il = method.Body.GetILProcessor();
        var nonblank = Instruction.Create(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, traits);
        il.Emit(OpCodes.Call, blank);
        il.Emit(OpCodes.Brfalse_S, nonblank);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Stfld, traits);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.Append(nonblank);
        il.Emit(OpCodes.Ret);
        return method;
    }

    // Precompute the same Enum.GetValues(...).Take(...), once at preload.
    // Each edit then needs only ordinal comparisons, even with extra slots.
    private static MethodDefinition MakeNameCheck(ModuleDefinition module, MethodDefinition name,
        out Instruction lookup, out Instruction any)
    {
        var code = name.Body.Instructions;
        int k = code.IndexOf(code.Single(i => i.OpCode == OpCodes.Ldtoken &&
            i.Operand is TypeReference type && type.FullName == "NPCName"));
        lookup = code[k];
        any = code[k + 9];
        Require(name.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject" &&
            name.Parameters[1].ParameterType.MetadataType == MetadataType.String &&
            code[k - 3].OpCode == OpCodes.Ldstr && Equals(code[k - 3].Operand, "None") &&
            Calls(code[k - 2], "System.String", "op_Inequality") &&
            code[k - 1].OpCode.Code is Code.Brfalse or Code.Brfalse_S && code[k - 1].Operand == code[k + 11] &&
            Calls(code[k + 1], "System.Type", "GetTypeFromHandle") &&
            Calls(code[k + 2], "System.Enum", "GetValues") &&
            code[k + 3].OpCode == OpCodes.Castclass && code[k + 4].OpCode == OpCodes.Ldc_I4_S &&
            Calls(code[k + 5], "System.Linq.Enumerable", "Take") &&
            code[k + 6].OpCode == OpCodes.Ldloc_0 && code[k + 7].OpCode == OpCodes.Ldftn &&
            code[k + 8].OpCode == OpCodes.Newobj && Calls(any, "System.Linq.Enumerable", "Any") &&
            code[k + 10].OpCode.Code is Code.Br or Code.Br_S && code[k + 10].Operand == code[k + 12] &&
            code[k + 11].OpCode == OpCodes.Ldc_I4_0 && code[k + 12].OpCode == OpCodes.Stfld &&
            code[k + 12].Operand is FieldReference field && field.DeclaringType.FullName == Npc &&
            field.Name == "overrideExisting",
            "Unexpected name lookup.");
        var predicate = ((MethodDefinition)code[k + 7].Operand).Body.Instructions;
        Require(predicate.Count == 7 && predicate[0].OpCode.Code is Code.Ldarga or Code.Ldarga_S &&
            predicate[1].OpCode == OpCodes.Constrained && predicate[1].Operand is TypeReference t && t.FullName == "NPCName" &&
            predicate[2].OpCode == OpCodes.Callvirt && predicate[3].OpCode == OpCodes.Ldarg_0 &&
            predicate[4].OpCode == OpCodes.Ldfld &&
            predicate[2].Operand is MethodReference toString && toString.Name == "ToString" &&
            predicate[4].Operand == code[k - 4].Operand && Calls(predicate[5], "System.String", "op_Equality") &&
            predicate[6].OpCode == OpCodes.Ret, "Unexpected name predicate.");

        int count = (sbyte)code[k + 4].Operand;
        var roster = module.GetType("NPCName").Fields.Where(f => f.HasConstant)
            .OrderBy(f => unchecked((uint)(int)f.Constant)).Take(count).ToArray();
        Require(roster.Length == count && roster[0].Name == "None" && roster.Any(f => f.Name == "Acacia") &&
            roster.All(f => !f.Name.StartsWith("CustomNPCSlot", StringComparison.Ordinal)) &&
            roster.Select(f => f.Constant).Distinct().Count() == count, "Unexpected NPC roster.");

        var method = new MethodDefinition(NameCheck, MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Boolean);
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var il = method.Body.GetILProcessor();
        var found = Instruction.Create(OpCodes.Ldc_I4_1);
        foreach (var npc in roster.Skip(1))
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, npc.Name);
            il.Emit(OpCodes.Call, (MethodReference)predicate[5].Operand);
            il.Emit(OpCodes.Brtrue, found);
        }
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.Append(found);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static bool Calls(Instruction i, string type, string name) =>
        i?.OpCode.Code is Code.Call or Code.Callvirt && i.Operand is MethodReference m &&
        m.DeclaringType.FullName == type && m.Name == name;

    private static bool Field(Instruction i, string type, string name) =>
        i?.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f &&
        f.DeclaringType.FullName == type && f.Name == name;

    private static void Change(Instruction i, OpCode op, object operand = null)
    {
        i.OpCode = op;
        i.Operand = operand;
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
