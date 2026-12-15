using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BepInEx;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Definition = CustomContentDefinition_NPC;

// Run only in a disposable copy with persistentDataPath redirected before startup.
[BepInPlugin("local.silverpine.acacia-editor-tests", "Acacia editor checks", "1.0.0")]
public sealed class EditorChecks : BaseUnityPlugin
{
    private static string report, message;
    private static GameObject root;

    private void Awake()
    {
        string game = Paths.GameRootPath;
        string marker = Path.Combine(game, "quit-to-menu-test.instance");
        if (!File.Exists(marker) || File.ReadAllText(marker).Trim() != "Isolated Acacia editor validation only"
            || Path.GetFullPath(Application.persistentDataPath) != Path.Combine(game, "TestData"))
            return;

        report = Path.Combine(game, "checks.txt");
        var h = new Harmony("local.silverpine.acacia-editor-tests");
        h.Patch(AccessTools.Method(typeof(InferenceServerSetupHandler), "SetUp"),
            prefix: new HarmonyMethod(typeof(EditorChecks), nameof(Skip)));
        h.Patch(AccessTools.Method(typeof(GeneralCustomContentEditorUI), "DisplayMessage"),
            prefix: new HarmonyMethod(typeof(EditorChecks), nameof(Capture)));
        h.Patch(AccessTools.Method(typeof(DialogBox), "DisplayTextNoDialog",
            new[] { typeof(string), typeof(DialogOption[]) }),
            prefix: new HarmonyMethod(typeof(EditorChecks), nameof(ConfirmTestOverwrite)));
        Run();
    }

    private static bool Skip() => false;
    private static bool ConfirmTestOverwrite(string text, DialogOption[] dialogOptions)
    {
        if (text != "Custom content definition \"Acacia\" already exists. Overwrite it?") return true;
        // Execute only the editor's Yes callback. No actual dialog was opened.
        var yes = dialogOptions.Single(option => option.label == "Yes");
        ((Action)yes.callback.GetInvocationList().Last())();
        return false;
    }

    private static bool Capture(string text, Action callback)
    {
        message = text;
        callback?.Invoke();
        return false;
    }

    private static void Check(bool pass, string name)
    {
        if (!pass) throw new Exception(name + " failed. Last editor message: " + message);
        File.AppendAllText(report, "PASS " + name + "\n");
    }

    private static GameObject Find(string label) => root.transform.Cast<Transform>()
        .Select(t => t.gameObject).FirstOrDefault(row => row.activeSelf &&
        row.GetComponentInChildren<TextMeshProUGUI>(true)?.text.Split('(')[0].Trim() == label);
    private static TMP_InputField Input(string label) => Find(label).GetComponentInChildren<TMP_InputField>(true);
    private static async Task Settle() { await Task.Yield(); await Task.Yield(); await Task.Yield(); }
    private static async Task Click(string label)
    {
        message = "";
        var row = Find(label);
        if (!row) throw new Exception("Missing row: " + label);
        row.GetComponentInChildren<Button>(true).onClick.Invoke();
        await Settle();
    }

    private static async Task Begin(string name)
    {
        await Click("Create Custom NPC");
        Input("Name").text = name;
        await Settle();
        Check(Input("Name").textComponent.color == Color.green && !Find("Occupation"),
            name + " turns green and enters default NPC mode");
    }

    private static async Task<Definition> Save(string name)
    {
        await Click("Save");
        Check(message.StartsWith("Successfully saved"), name + " saves");
        var saved = (Definition)SILCFile.LoadFromPath(Path.Combine(Application.persistentDataPath,
            "Definitions", "NPC_" + name + ".silc")).GetDefinition();
        Check(saved.overrideExisting && saved.enabled && saved.customContentName == name,
            name + " reloads as an enabled override");
        return saved;
    }

    private static void CheckRoster()
    {
        var helper = typeof(GeneralCustomContentEditorUI).GetMethod("AcaciaCustomContent_IsDefaultName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        bool preloader = File.Exists(Path.Combine(Paths.GameRootPath, "BepInEx", "patchers",
            "AcaciaCustomContentPatcher.dll"));
        Check((helper != null) == preloader, "Active implementation matches test configuration");
        if (helper == null) return; // Also used to test the standalone Harmony build.
        var matches = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), helper);
        var names = (NPCName[])Enum.GetValues(typeof(NPCName));
        var cases = names.Select(n => n.ToString()).Concat(new[] { "", "acacia", "Acacia ", "Acaci", "She", null });
        Check(cases.All(s => matches(s) == (s != "None" && names.Take(11).Any(n => n.ToString() == s))),
            "Default-name lookup matches game for all " + names.Length + " enum values and six boundary cases");
        string[] inputs = { "A", "Ac", "Aca", "Acac", "Acaci", "Acacia", "Hayden", "Orson", "Newcomer" };
        Func<string, bool> native = s => s != "None" && ((NPCName[])Enum.GetValues(typeof(NPCName)))
            .Take(11).Any(n => n.ToString() == s);
        long Measure(Func<string, bool> action)
        {
            foreach (string s in inputs) action(s);
            int hits = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int pass = 0; pass < 1000; pass++)
                foreach (string s in inputs) if (action(s)) hits++;
            clock.Stop();
            if (hits != 3000) throw new Exception("Incorrect name lookup count");
            return clock.ElapsedTicks;
        }
        var oldTicks = Measure(native);
        var newTicks = Measure(matches);
        File.AppendAllText(report, $"9000 name lookups: {oldTicks} original / {newTicks} patched " +
            $"ticks at {System.Diagnostics.Stopwatch.Frequency} Hz\n");
    }

    private static async void Run()
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var errors = AccessTools.Field(typeof(MainMenuUI), "customContentErrors");
            while (!MainMenuUI.Instance || !GeneralCustomContentEditorUI.Instance ||
                   errors.GetValue(MainMenuUI.Instance) != null)
            {
                if (clock.Elapsed.TotalSeconds > 75) throw new TimeoutException("Main menu");
                await Task.Yield();
            }
            var editor = GeneralCustomContentEditorUI.Instance;
            root = (GameObject)AccessTools.Field(editor.GetType(), "rootGameObject").GetValue(editor);
            editor.GetComponent<CallbackWindow>().Open(null);
            await Settle();
            var npc = NeuralNPC.neuralNPCs[NPCName.Acacia];
            string original = npc.personalityTraits;
            Check(!string.IsNullOrWhiteSpace(original) && !Definition.loaded.ContainsKey("Acacia"),
                "Clean profile with original Acacia");
            CheckRoster();
            await Begin("Acacia");
            Input("Name").text = "Newcomer";
            await Settle();
            Check(Find("Occupation") && Input("Name").textComponent.color == Color.white,
                "Renaming back to a new NPC restores normal fields");
            Input("Custom Player Character Definition Name").text = "Example Custom Character";
            Input("Public Character Description").text = "%NAME% is a %SEX% %SPECIES%.";
            Input("Private Character Description").text = "%NAME% is a %SEX% %SPECIES%.";
            await Click("Save");
            Check(message.Contains("two personality traits"), "New NPC still requires traits");
            Input("Custom Player Character Definition Name").text = "";
            Input("Public Character Description").text = "";
            Input("Private Character Description").text = "";
            Input("Name").text = "She";
            await Settle();
            Check(Input("Name").textComponent.color == Color.red, "Pronouns stay red");
            await Click("Save");
            Check(message.StartsWith("Name can't be"), "Pronoun restriction remains");
            Input("Name").text = "Acacia";
            await Settle();
            Input("Personality Traits").text = "quiet";
            await Click("Save");
            Check(message.Contains("two personality traits"), "One replacement trait is rejected");
            Input("Personality Traits").text = "";
            Input("Public Character Description").text = "%NAME% is a %SEX% %SPECIES%. Public test.";
            await Click("Save");
            Check(message.StartsWith("Private character description"), "Paired description validation remains");
            Input("Private Character Description").text = "%NAME% is a %SEX% %SPECIES%. Private test.";
            await Click("Set Knowledge");
            await Click("Add New");
            await Click("Unnamed");
            Input("Entry Name").text = "Forest";
            Input("Content").text = "%NAME% remembers the trees.";
            await Click("Back");
            await Click("Back");
            var acacia = await Save("Acacia");
            Check(acacia.personalityTraits == "", "Cleared traits stored as empty");
            Check(acacia.publicCharacterDescription.Contains("Public test") &&
                  acacia.privateCharacterDescription.Contains("Private test") &&
                  acacia.knowledgeEntries.Single().lore.Contains("trees"), "Both descriptions and knowledge reload");
            await Click("Show Loaded Custom Content Definitions");
            await Click("Acacia");
            Input("Personality Traits").text = "curious, kind";
            Check((await Save("Acacia")).personalityTraits == "curious, kind", "Explicit traits saved on overwrite");
            await Click("Show Loaded Custom Content Definitions");
            await Click("Acacia");
            Check(Input("Name").textComponent.color == Color.green &&
                Input("Personality Traits").text == "curious, kind", "Saved Acacia reopens as an override");
            Input("Personality Traits").text = "";
            acacia = await Save("Acacia");
            Check(acacia.personalityTraits == "" && acacia.knowledgeEntries.Single().lore.Contains("trees"),
                "Clearing previously saved traits preserves Acacia's knowledge");
            await Begin("Hayden");
            Check((await Save("Hayden")).personalityTraits == "", "Untouched empty field saves");
            await Begin("Rosalyn");
            Input("Personality Traits").text = "quiet, kind";
            Check((await Save("Rosalyn")).personalityTraits == "quiet, kind", "Two traits retained");
            await Begin("Orson");
            Input("Personality Traits").GetComponent<InputFieldConstraint>().OnValueChanged(" \t ");
            var orson = await Save("Orson");
            string orsonOriginal = NeuralNPC.neuralNPCs[NPCName.Orson].personalityTraits;
            await Begin("Mirel");
            // TMP emits strings. Simulate a null model value without passing
            // null to unrelated UI listeners (e.g. the live character counter).
            var input = Input("Personality Traits").GetComponent<InputFieldConstraint>();
            ((Action<string>)input.OnValueChanged.GetInvocationList().First(d =>
                d.Method.DeclaringType.DeclaringType == typeof(ListUIItem_SmallInputField)))(null);
            Check((await Save("Mirel")).personalityTraits == "", "Null callback saved as empty");
            // Simulate a whitespace-only definition created by an earlier release.
            acacia.personalityTraits = " \t\u00a0";
            new SILCFile(acacia).SaveToDefinitionsFolder();
            string path = Path.Combine(Application.persistentDataPath, "Definitions", "NPC_Acacia.silc");
            Definition.loaded["Acacia"] = (Definition)SILCFile.LoadFromPath(path).GetDefinition();
            var spawn = AccessTools.Method(typeof(CustomNPCManager), "SpawnInNPCs");
            spawn.Invoke(CustomNPCManager.Instance, null);
            Check(NeuralNPC.neuralNPCs[NPCName.Acacia] == npc && npc.personalityTraits == original &&
                  !npc.IsCustomNPC(), "Existing Acacia retains built-in traits");
            Check(NeuralNPC.neuralNPCs[NPCName.Rosalyn].personalityTraits == "quiet, kind",
                "Real replacement applied");
            Check(orson.personalityTraits == "" &&
                  NeuralNPC.neuralNPCs[NPCName.Orson].personalityTraits == orsonOriginal,
                "Whitespace normalized on disk and ignored in game");
            Check(Definition.loaded["Acacia"].personalityTraits == "" &&
                ((Definition)SILCFile.LoadFromPath(path).GetDefinition()).personalityTraits == acacia.personalityTraits,
                "Older file normalized in memory without rewriting it");
            string visible = npc.GetFinalCharacterDescription(false);
            string hidden = npc.GetFinalCharacterDescription(true);
            Check(visible.Contains("Public test") && !visible.Contains("Private test") &&
                hidden.Contains("Private test") && !hidden.Contains("Public test"),
                "Public and private text stay separate");
            var active = Definition.loaded["Acacia"];
            var art = CustomContentDefinition_PlayerCharacter.loaded["Example Custom Character"];
            art.allowedSexes[0] = npc.sex;
            var mover = npc.GetComponent<EntityMover>();
            var oldSprite = mover.nonDirectionalSprite;
            active.customPlayerCharacterDefinitionName = "Example Custom Character";
            active.personalityTraits = "curious, kind";
            active.enabled = false;
            spawn.Invoke(CustomNPCManager.Instance, null);
            Check(npc.personalityTraits == original && mover.nonDirectionalSprite == oldSprite,
                "Disabled override leaves Acacia untouched");
            active.enabled = true;
            spawn.Invoke(CustomNPCManager.Instance, null);
            Check(NeuralNPC.neuralNPCs[NPCName.Acacia] == npc && npc.personalityTraits == "curious, kind" &&
                art.assets.smallSprite && mover.nonDirectionalSprite == art.assets.smallSprite &&
                mover.nonDirectionalSprite != oldSprite, "Sprite and explicit traits apply to the same Acacia");
            File.AppendAllText(report, "ALL PASSED\n");
            Application.Quit(0);
        }
        catch (Exception e)
        {
            File.AppendAllText(report, e + "\n");
            Application.Quit(3);
        }
    }
}
