using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features;

/// <summary>
/// The real colors and textures for a 3D view: of your own character as it is now, and of clothes from mods that you do not wear.
/// Every view has one of its own.
/// </summary>
public sealed partial class BodyColors(IDalamudPluginInterface pi, IDataManager data, IFramework framework, Logger logger) : IDisposable
{
    // Another dye does not load the models again, so look now and then.
    private const int LookEvery = 2000;
    private const int GoneAfter = 20000;

    /// <summary>In which order the game has the slots. Advanced dyes are saved by these numbers.</summary>
    private static readonly string[] SlotOrder = ["met", "top", "glv", "dwn", "sho", "ear", "nek", "wrs", "rir", "ril"];

    /// <summary>A model that is shown.</summary>
    /// <param name="GamePath">Where the game has it, or null for what the character wears.</param>
    /// <param name="Files">The files of the mod it is from, by game path. Null for what the character wears.</param>
    /// <param name="Version">Which version of its materials the mod asks for, or 0 if it does not say.</param>
    public sealed record Piece(ViewerModelPart Part, string? GamePath = null, IReadOnlyDictionary<string, string>? Files = null, int Version = 0);

    private List<Piece> _of = [];
    private volatile bool _busy;
    private string _key = string.Empty;
    private long _nextLook;
    private long _usedAt;
    private Timer? _cleaner;
    private LookPainter.Memory _memory = new();
    private int _version;

    /// <summary>Changes when a model got its colors or lost them, so the picture has to be drawn again.</summary>
    public int Version
        => Volatile.Read(ref _version);

    /// <summary>Everything that has to be asked on the thread of the game.</summary>
    /// <param name="Files">What is really used for every game path of the character.</param>
    /// <param name="State">How Glamourer has the character now, written like a design. Null without Glamourer.</param>
    private sealed record Question(Dictionary<string, string> Files, JObject? State, WornColors Worn, ushort Race, ushort Index, bool IsFull);

    /// <summary>Colors the models if that is asked for, and makes them grey again if not. Call it on every frame in which they are shown.</summary>
    /// <param name="find">Gives all models that are shown. They get their colors a moment later.</param>
    public void Update(Func<IEnumerable<Piece>> find, nint address, bool inColor, bool isFull)
    {
        var now = Environment.TickCount64;
        Interlocked.Exchange(ref _usedAt, now);
        if (_busy || address == 0)
            return;

        if (!inColor)
        {
            Clear();
            return;
        }

        var pieces = find().ToList();
        if (pieces.Count == 0)
            return;

        var same = pieces.Count == _of.Count && !pieces.Where((p, i) => p.Part != _of[i].Part).Any();
        if (now < _nextLook && (same || _key.Length == 0))
            return;

        _nextLook = now + LookEvery;
        try
        {
            var index = BoneSkeletonReader.ObjectIndex(address);
            var worn = BoneSkeletonReader.ColorsOf(address);
            var state = StateOf(index);
            var key = KeyOf(worn, state, isFull);
            if (same && key == _key)
                return;

            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, paths) in new global::Penumbra.Api.IpcSubscribers.GetGameObjectResourcePaths(pi).Invoke(index).FirstOrDefault() ?? [])
            foreach (var path in paths)
                files.TryAdd(path, file);

            var question = new Question(files, state, worn, BoneSkeletonReader.RaceCode(address), index, isFull);
            if (question.Race == 0 || files.Count == 0)
                return;

            // When something was only added, the rest keeps the colors it has.
            var before = _of.Select(p => p.Part).ToHashSet();
            var isMore = key == _key && before.IsSubsetOf(pieces.Select(p => p.Part));
            foreach (var gone in before.Except(pieces.Select(p => p.Part)))
                gone.Paints = null;
            if (!isMore)
                _memory = new LookPainter.Memory();
            _cleaner ??= new Timer(_ => Clean(), null, 10000, 10000);
            var (work, memory) = (isMore ? pieces.Where(p => !before.Contains(p.Part)).ToList() : pieces, _memory);
            (_of, _key, _busy) = (pieces, key, true);
            Task.Run(() => Paint(work, question, memory));
        }
        catch (Exception ex)
        {
            // It stays grey then.
            _nextLook = now + 5 * LookEvery;
            logger.Debug($"Asking for the colors of the character failed: {ex.Message}");
        }
    }

    /// <summary>What Glamourer has on the character, also its advanced dyes. Null without Glamourer: then only the normal colors and dyes are known.</summary>
    private JObject? StateOf(int index)
    {
        try
        {
            return pi.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState").InvokeFunc(index, 0).Item2;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Changes with every color of the character.</summary>
    private static string KeyOf(WornColors worn, JObject? state, bool isFull)
    {
        var text = new StringBuilder(isFull ? "full" : "").Append(Convert.ToHexString(worn.Customize)).AppendJoin(',', worn.Stains)
            .Append(state?["Customize"]).Append(state?["Parameters"]).Append(state?["Materials"]).Append(state?["Equipment"]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Mixes the colors. Runs in the background.</summary>
    private void Paint(List<Piece> pieces, Question question, LookPainter.Memory memory)
    {
        try
        {
            // Almost everything is known already. The rest is asked one by one, such as the skin below clothes that cover it.
            var others = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            byte[]? Read(string path)
                => ReadFile(question.Files.GetValueOrDefault(path) ?? others.GetOrAdd(path, p => ResolveNow(p, question.Index)));

            var colors = LookColors.Of([question.State], question.Worn, data.GetFile("chara/xls/charamake/human.cmp")?.Data);
            var isWet = (question.State?["Customize"] as JObject)?["Wetness"] is JObject wet && wet.Value<int?>("Value") is > 0;
            // Xaela have a skin of their own.
            var hasOtherBody = question.Race is 1301 or 1401 && question.Worn.Customize.ElementAtOrDefault(4) == 12;
            var worn = question.Files.Keys.Where(IsMaterial).ToList();
            // First all of it with small textures, which shows colors in a moment. Then the sharp ones take their place.
            // In both, the body first, as you look at that the most.
            var quick = new LookPainter.Memory();
            foreach (var largest in (int[])[LookPainter.FirstLook, int.MaxValue])
            foreach (var mod in pieces.GroupBy(p => p.Files).OrderBy(g => g.Key != null))
            {
                // Two mods can change the same file, so each one is read by itself. Skin always comes from your own body.
                var files = mod.Key;
                byte[]? ReadMod(string path)
                    => files != null && !path.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase) && files.TryGetValue(path, out var file) ? ReadFile(file) : Read(path);

                var painter = new LookPainter(ReadMod, question.Race, hasOtherBody, colors, isWet, question.IsFull, largest == int.MaxValue ? memory : quick, largest);
                painter.PaintAll(mod.Select(piece => ModelOf(piece, question, worn)).ToList());
                Interlocked.Increment(ref _version);
                if (!painter.Missing.IsEmpty)
                    logger.Debug($"Colors of the 3D view: nothing found for {string.Join(", ", painter.Missing.Distinct())}");
            }
        }
        catch (Exception ex)
        {
            logger.Problem($"Coloring the 3D view failed: {ex}");
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _busy = false;
        }
    }

    private static bool IsMaterial(string path)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    /// <summary>A file of a mod, or of the game itself.</summary>
    private byte[]? ReadFile(string file)
    {
        if (Path.IsPathRooted(file))
            return Sculpt.SculptLive.AnyCase(file) is { } found ? File.ReadAllBytes(found) : null;
        return data.FileExists(file) ? data.GetFile(file)?.Data : null;
    }

    /// <summary>Which file the game would use for a path. Waits for the thread of the game.</summary>
    private string ResolveNow(string path, int index)
        => framework.RunOnFrameworkThread(() =>
        {
            try
            {
                return new global::Penumbra.Api.IpcSubscribers.ResolveGameObjectPath(pi).Invoke(path, index) is { Length: > 0 } file ? file : path;
            }
            catch (Exception)
            {
                return path;
            }
        }).GetAwaiter().GetResult();

    /// <summary>Where a model is worn, and where its materials are.</summary>
    private static LookPainter.Model ModelOf(Piece piece, Question question, List<string> worn)
    {
        var part = piece.Part;
        var path = piece.GamePath ?? question.Files.Keys.FirstOrDefault(p => p.EndsWith("/" + part.Label, StringComparison.OrdinalIgnoreCase));
        // Bare skin below clothes is not in the game now, so its place comes from its name.
        if (path == null)
            path = ItemRegex().Match(part.Label) is { Success: true } item
                ? $"chara/{(item.Groups[1].Value == "a" ? "accessory" : "equipment")}/{item.Groups[1].Value}{item.Groups[2].Value}/model/{part.Label}"
                : part.Label;

        var slot = part.Kind switch
        {
            "Hair"          => 10,
            "Face"          => 11,
            "Ear" or "Tail" => 12,
            _               => GlassesRegex().IsMatch(path) ? 16 : Array.FindIndex(SlotOrder, s => path.EndsWith($"_{s}.mdl", StringComparison.OrdinalIgnoreCase)),
        };
        // A mod can bring several versions of a material with the same name. The one it asks for goes first.
        var version = $"/v{Math.Max(1, piece.Version):D4}/";
        var known = piece.Files == null ? worn : piece.Files.Keys.Where(IsMaterial).OrderBy(k => !k.Contains(version, StringComparison.OrdinalIgnoreCase)).ThenBy(k => k, StringComparer.Ordinal).ToList();
        return new LookPainter.Model(part, path, slot, Math.Max(1, piece.Version), known);
    }

    /// <summary>Which version of its materials a mod asks for, for an item. 0 if it says nothing about it.</summary>
    /// <param name="changes">What the mod tells the game, the last one counts.</param>
    public static int VersionOf(string gamePath, IEnumerable<JObject> changes)
    {
        if (ItemRegex().Match(Path.GetFileName(gamePath)) is not { Success: true } item)
            return 0;

        var (type, id) = (item.Groups[1].Value.ToLowerInvariant() == "a" ? "Accessory" : "Equipment", int.Parse(item.Groups[2].Value));
        var slot = Path.GetFileNameWithoutExtension(gamePath).Split('_')[^1].ToLowerInvariant() switch
        {
            "met" => "Head", "top" => "Body", "glv" => "Hands", "dwn" => "Legs", "sho" => "Feet",
            "ear" => "Ears", "nek" => "Neck", "wrs" => "Wrists", "rir" => "RFinger", "ril" => "LFinger", _ => string.Empty,
        };
        return changes.Where(c => (string?)c["Type"] == "Imc").Select(c => c["Manipulation"]).OfType<JObject>()
            .Where(w => (string?)w["ObjectType"] == type && int.TryParse($"{w["PrimaryId"]}", out var number) && number == id && (string?)w["EquipSlot"] == slot)
            .Select(w => int.TryParse($"{w["Entry"]?["MaterialId"]}", out var version) ? version : 0).LastOrDefault();
    }

    /// <summary>Textures take a lot of memory. So they go when nobody looks at them any more.</summary>
    private void Clean()
    {
        if (!_busy && Environment.TickCount64 - Interlocked.Read(ref _usedAt) > GoneAfter)
            Clear();
    }

    private void Clear()
    {
        if (_of.Count == 0)
            return;

        foreach (var piece in _of)
            piece.Part.Paints = null;
        (_of, _key, _nextLook, _memory) = ([], string.Empty, 0, new LookPainter.Memory());
        Interlocked.Increment(ref _version);
    }

    public void Dispose()
        => _cleaner?.Dispose();

    [GeneratedRegex(@"^c\d{4}([ea])(\d{4})_", RegexOptions.IgnoreCase)]
    private static partial Regex ItemRegex();

    [GeneratedRegex(@"e5[5-9]\d\d_met\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex GlassesRegex();
}
