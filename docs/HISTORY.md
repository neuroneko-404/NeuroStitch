# How Neuro Stitch came to be

Notes for maintainers, written afterwards (25 December 2026) from the commits and the notes made while building. `MAINTAINING.md` says how things work now. This file says **why** they are that way, so nobody has to find that out twice.

The short codes are commits: `git show 930ef3a` shows one.

## Where it started
As the tabs NeuroFit and NeuroStitch of Neuro Bone Editor. On 22 December 2026 they became a plugin of their own (`930ef3a`): one simple tool for clothes, apart from bones and body.

Fitting clothes to a body by itself did **not** come along (`a3d95bb`). Here clothes are changed by hand. The old fitting code is still in the history of Neuro Bone Editor, at commit `5e85bd8`.

## Timeline
| Version | What | Commit |
| --- | --- | --- |
| 0.1.0.0 | Edit clothes by hand, and stitch pieces of mods together | `a3d95bb` |
| 0.1.0.1 | Move one loose object, such as one ear | `499f4bd` |
| 0.1.0.2 | Merge mods | `2f59e02` |
| 0.1.0.5 to 0.1.0.7 | Whole part, whole tail, left and right ear | `3f7363a` to `ad588c1` |
| 0.1.0.8 | Opens blank, and Try on is a button | `9ba5af8` |
| 0.1.0.12 | Undo of saves, Item & race, free items, Copy problem, license AGPL-3.0 (Luna is AGPL) | `1ab1590` |
| 0.1.0.13 | Counts materials, and shares equal ones | `47aa605` |
| 0.2.0.0 | Idles & dances, ruler, poses, side menu | `00116c3` |
| 0.2.1.3 | Idles and dances in 3D, From and To | `8b2ac92` |
| 0.2.1.4 | Battle idles and the normal standing idle | `cb7de60` |
| 0.2.1.6 | Pieces that follow each other, and much less memory for big mods | `844f98b` |

## Why it is built this way

**Changes stay in the plugin until they are saved in the mod.** Not every brush stroke should become an option in Penumbra.

**The window opens blank,** with the bare body and the list of mods. Showing the mod of last time again was not wanted. What was not saved is kept behind the button "Go on with ...".

**Toggles work without the plugin.** A mod with saved toggles has to work for people who do not have Neuro Stitch. So `ModOptionWriter` points the options of the mod to copies, and `made_from.json` remembers the original.

**The names "Neuro fit" and "Neuro show and hide" in mods stay,** also where the window says something else. Mods that were saved earlier are found by them.

**Undo works per save** (`ModHistory.cs`). Models are put aside instead of deleted. Saves from before 0.1.0.12 are not in it.

**One tail and one pair of ears.** The game shows no more than that. The plugin says so in red and does not cut by itself, because only the user knows which one should go.

**Use `logger.Problem(...)` instead of `logger.Error(...)`.** Then it is also in the report of the Copy problem button.

## Limits of the game
| Limit | What happens | Where it is handled |
| --- | --- | --- |
| 10 materials per model | More can not be shown | Counter in Stitch. `StitchWriter.SameMaterials` shares equal ones |
| 16 MB of points per model | The model falls apart in the game | Joining is stopped with a message (`8234ff1`) |
| 32 toggles | Penumbra can not hold more | A message when saving |
| Race and number in the material name of tails, ears and hair | The piece is invisible if they do not match | Names are changed when a piece lands somewhere else |
| An animation with more bones than the skeleton | **The game crashes** | `PapMotion.Fits` refuses it |

## 1.0: the full color preview
The 3D views can show the real colors and textures (`BodyColors.cs`, `LookPainter.cs`, `Paint.cs`), in full detail if wanted, and can be drawn on the graphics card (`GpuRasterizer.cs`). All of it is off at first. The Cotton candy background and, in the Bone Editor, the "Pieces of clothes" row stay in the dev build.

## Lessons that cost time
- **Mods are messy.** Empty or broken group files, dots in folder names, the same group name twice, files that point outside the mod, files that are not there. All of these exist, and one of them may not stop the rest (`caf66e8`, `8234ff1`).
- **File swaps count too.** Mods that swap items have no files of their own, and were first called incomplete.
- **A texture can be used by a piece of another item,** or lie directly in the folder of the item. Item & race has to take those along.
- **A tail is often four or more parts** (fur, core, bow, beads), and an ear has many loose layers. That is why Whole tail, Left ear and Right ear exist: one click left pieces behind.
- **Animations have their name inside the file as well.** Changing only the path does nothing: `PapNames.cs` changes the names in the `.pap` and its timelines too.
- **Big mods** are more than 500 MB, and that times every race. Holding all models at once filled the memory (`5e572bd`).
- **Shared files:** `SculptMesh.cs`, `TailWeights.cs`, `MeshRasterizer.cs` and `ModelMeshLoader.cs` are in Neuro Bone Editor too. A fix in one belongs in the other.
