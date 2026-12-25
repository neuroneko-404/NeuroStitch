# Maintaining Neuro Stitch

A short guide for whoever works on the code next. Every file also starts with a few words on what it is for. `HISTORY.md` tells why things are the way they are.

## Build
From the `NeuroStitch` folder (needs the .NET SDK; get the submodules first with `git submodule update --init --recursive`):

```
DOTNET_ROLL_FORWARD=Major dotnet build -c Release
```

The plugin ends up in `NeuroStitch/bin/Release`. To try it in the game, add that folder as a dev plugin location in Dalamud.

## Where things are
| Folder or file | What is in it |
| --- | --- |
| `Plugin.cs` | The start. Makes every service and page once. |
| `UI/MainWindow.cs` | The window, its menu and the settings. `WindowManager.cs` = the chat commands. |
| `UI/ClothesView*.cs` | Edit clothes and Stitch. `.Panel` = left side, `.Items` = the pieces, `.Picture` = the 3D view, `.Stitch` = making the new mod. |
| `UI/MergeView.cs`, `ChangeView.cs`, `EmoteView.cs`, `UndoView.cs` | The other pages: merge mods, other item or race, idles and dances, undo. |
| `UI/NeuroStyle.cs` | Colors, buttons and notes. Use these instead of making new ones. |
| `UI/PatchNotes.cs`, `NeuroNews.cs` | The patch notes, and the NEW mark on new functions. |
| `Features/Sculpt/ModModels.cs` | Reads which models a mod has, and which of them its options turn on. |
| `Features/Sculpt/ModOptionWriter.cs` | **Changes a mod**: adds an option with the changed models. `ModHistory.cs` remembers how it was, for undo. |
| `Features/Sculpt/StitchWriter.cs`, `ModelJoiner.cs` | Pieces of several mods in one new mod, or in one model. |
| `Features/Merge/ModMerger.cs` | Whole mods and upscales in one new mod. |
| `Features/Merge/ModMover.cs` | A copy of a mod on another item, or for more races. |
| `Features/Merge/EmoteMover.cs`, `PapNames.cs` | A copy of a mod whose animations play on other emotes. |
| `Features/Sculpt/SculptLive.cs`, `Merge/MergeLive.cs` | Everything that talks to Penumbra and the game. |
| `Features/ModelMeshLoader.cs`, `Sculpt/SculptModelWriter.cs` | Read and write game models (.mdl). |
| `Features/MeshRasterizer.cs`, `SeeThrough.cs` | Draw the 3D views, without the graphics card. |
| `submodules/` | Penumbra, Luna and other libraries. Never change them here. |

## How a new mod is made
Merge, other item or race, and idles all work the same way:

1. `MergeLive.SourceOf` asks Penumbra which options are on (main thread).
2. `Make` works out a plan in the background. It only reads the old mod.
3. `Write` puts everything in a folder ending in `.writing` and gives it its real name at the very end, so a half made mod never shows up.
4. `MergeLive.Add` tells Penumbra about it (main thread).

## Rules that keep it working
- **The mod of the user comes first.** Only `ModOptionWriter` and `ModHistory` may write in a mod that is there already. Everything else makes a new one.
- **A mod is made by someone else.** Never trust a path in it: check it with `ModModels.StaysInside` or `ModMerger.IsInside`. Files can be missing or broken, and one bad file may not stop the rest.
- **Capitals in names:** Windows does not mind them, Linux does. Find files with `SculptLive.AnyCase`.
- **Main thread:** Penumbra and the memory of the game may only be used there. Reading files and models goes in the background, or the game stands still.
- **Memory:** mods can be more than 500 MB, and that times every race. Do not keep all models in memory: use `Plan.Changes` or `Plan.Scratch`.
- **Order of options:** the highest priority wins, then the last group, as in Penumbra.
- **Saved numbers:** do not change what an existing enum value means. Settings and saves use them.
- **No `stackalloc` inside a loop.** It can crash the game.
- **Texts in the window:** short and in simple English.

## Making a release
1. Set the version in `NeuroStitch.csproj`, `NeuroStitch.json` and `repo.json` (with its 3 download links).
2. A new function gets a short line in `PatchNotes.cs`. Small fixes do not.
3. Commit, then build from a clean clone with `-p:DebugType=none` and a `PathMap`, so no paths of your computer end up in the DLL.
4. Zip the contents of `bin/Release` as `NeuroStitch.zip`, with both license files.
5. Push the tag, make the GitHub release with the zip, check the download, and only then push `main`.
6. Copy the entry of `repo.json` into that of Neuro Bone Editor: people install both plugins from that list.
