# Acacia Custom Content Patcher

BepInEx preloader for Silverpine 1.7.3. Version 1.1.0.

Created by **Saelac and ChatGPT**.

## Install and use

Place `AcaciaCustomContentPatcher.dll` in `BepInEx/patchers/` and restart the game. No separate Harmony plugin is needed. The patch runs in memory and does not replace the game assembly on disk.

In the custom content editor, create an NPC definition or edit an existing one. Enter exactly `Acacia`. Her name should turn green and the editor should switch to modifying a default NPC. Save the enabled definition to use it with the original character.

- Leave **Personality Traits** empty to keep the character's built-in traits. Clear any unwanted traits in previously saved definitions and save again. This patch does not rewrite your files automatically.
- An explicit replacement still needs at least two traits separated by a comma and a space, such as `quiet, kind`. New NPCs still require traits.
- Silverpine handles sprites, knowledge, relationships and descriptions normally. Supplying both descriptions replaces the physical-description portion while keeping the built-in character text. The original character and routines are not duplicated.

## Changes in 1.1.0

The patcher follows the editor's Name and Save bindings, checks the affected instructions before changing them, and skips incompatible layouts. It builds the default-name comparisons once at startup from the game's roster. Both save validation and override application treat null, empty and whitespace-only traits as unspecified, including older files loaded into memory.

## Build and test

From this directory in the game's `Plugin Development` folder, run:

```powershell
dotnet build AcaciaCustomContentPatcher.csproj -c Release
dotnet run --project Tests/Checks.csproj -c Release
```

The patcher targets .NET Standard 2.0 and references the local BepInEx Mono.Cecil. The .NET 9 checks patch an in-memory copy of the game assembly, test compatibility and idempotence, and measure the generated name lookup.

`Tests/Runtime` is a separate developer-only integration test. Do not install it in your game. In a disposable Silverpine copy, use the QuitToMainMenu test isolation patcher to redirect persistent data to a fresh `TestData` folder. Include the example player character and a `quit-to-menu-test.instance` marker containing `Isolated Acacia editor validation only`. Build `Tests/Runtime/Runtime.csproj` in Release, place `AcaciaEditorChecks.dll` in the copy's `BepInEx/plugins/`, and start the copy in batch mode. The test verifies the marker and redirected path, exercises the editor and override application, writes `checks.txt`, and exits.
