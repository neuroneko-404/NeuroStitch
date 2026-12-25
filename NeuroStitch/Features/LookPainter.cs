using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.MaterialStructs;
using Penumbra.GameData.Files.StainMapStructs;
using Penumbra.GameData.Structs;

namespace NeuroStitch.Features;

/// <summary>
/// Mixes the colors of every material of a look, the way the shaders of the game do: textures, skin, hair, eyes, dyes and shine.
/// What it does not do: reflections, woven patterns, face paint and effects.
/// </summary>
/// <param name="read">Reads a file of the look by game path. Null if it is not there.</param>
/// <param name="race">Race code of the look, such as 801.</param>
/// <param name="hasOtherBody">Some clans, such as Xaela, have a skin of their own.</param>
/// <param name="colors">Skin, hair, eyes and dyes.</param>
/// <param name="shared">For painters that work on the same picture.</param>
/// <param name="isFull">Textures as large as they are, up to 4096. That can take more than a gigabyte.</param>
/// <param name="largest">No texture larger than this, for a first quick look.</param>
public sealed partial class LookPainter(Func<string, byte[]?> read, ushort race, bool hasOtherBody, LookColors colors, bool isWet, bool isFull = false, LookPainter.Memory? shared = null, int largest = int.MaxValue)
{
    // How large the textures may be, and until how much memory in total. What comes after that gets the next smaller size.
    private static readonly (int Size, long Limit)[] Normal = [(2048, 450L << 20), (1024, 560L << 20)];
    private static readonly (int Size, long Limit)[] Full = [(4096, 1400L << 20), (2048, 1700L << 20), (1024, 1900L << 20)];
    private const int SmallestSize = 512;

    // The pattern that moves over a surface, such as on animated lenses.
    private const uint MovingSampler = 0xFEA0F3D2;

    // From how much there has to be something at all, and whether a material can be see-through.
    private const uint LeastAlpha = 0x29AC0223;
    private const uint SeeThroughFlag = 0x10;
    private readonly Memory _memory = shared ?? new Memory();

    /// <summary>How much the textures take. Several painters can share one, so together they stay below the limit.</summary>
    public sealed class Memory
    {
        public long Used;
    }

    private readonly Lazy<StmFile<DyePack>?> _dyes = new(() => Dyes<DyePack>(read(DyePack.DefaultStmPath)));
    private readonly Lazy<StmFile<LegacyDyePack>?> _oldDyes = new(() => Dyes<LegacyDyePack>(read(LegacyDyePack.DefaultStmPath)));

    /// <summary>
    /// Reads a file. Some textures of the game can not be read here, such as the one with many kinds of shine that Eve skin uses.
    /// The colors do not need those, so that gives a file that is there but empty, and the rest of the material is still painted.
    /// </summary>
    private byte[]? Read(string path)
    {
        try
        {
            return read(path);
        }
        catch (Exception)
        {
            return [0];
        }
    }

    /// <summary>For what should not be seen at all.</summary>
    private static readonly Paint Nothing = new(4, 4, (_, _) => default);

    /// <summary>Materials that are not there, or could not be read.</summary>
    public readonly System.Collections.Concurrent.ConcurrentBag<string> Missing = new();

    private static StmFile<T>? Dyes<T>(byte[]? file) where T : unmanaged, IDyePack
        => file is { Length: > 0 } ? new StmFile<T>(file) : null;

    /// <summary>How large the textures of the first look are: there in a moment, and then sharpened.</summary>
    public const int FirstLook = 512;

    /// <summary>One model of the look.</summary>
    /// <param name="Slot">Where it is worn, in the order of the game: 0 to 9 for items, then hair, face and tail, and 16 for glasses. -1 for the body itself.</param>
    /// <param name="Version">Which version of the materials the item has.</param>
    /// <param name="Known">Full paths of the materials, for things that are worn now.</param>
    public sealed record Model(ViewerModelPart Part, string GamePath, int Slot, int Version, IReadOnlyList<string> Known);

    /// <summary>Colors all models. Each one gets its paint when all of them are ready.</summary>
    public void PaintAll(IReadOnlyList<Model> models)
    {
        var work = models.SelectMany(m => m.Part.Materials.Select(p => (Model: m, Mesh: p.Key, Name: p.Value)))
            // What you look at most gets the largest textures: the face, skin, hair, and then the big pieces of clothing.
            .OrderBy(w => w.Model.Slot == 11 ? 0 : SkinRegex().IsMatch(w.Name[(w.Name.LastIndexOf('/') + 1)..]) ? 1 : w.Model.Slot is 10 or 1 or 3 ? 2 : 3).ToList();
        // The same material on several pieces is only mixed once. Two paints for eyes: the right one and the left one.
        var done = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Paint[]?>>();
        var found = new Paint[]?[work.Count];
        Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(isFull ? 2 : 4, Paint.Workers) }, i =>
        {
            var (model, mesh, name) = work[i];
            var number = model.Part.MaterialNumbers.GetValueOrDefault(mesh);
            var path = PathsOf(model, name).FirstOrDefault(p => Read(p) is { Length: > 0 });
            if (path == null)
            {
                // Mods with several choices keep all of them in one model, and only bring the material of the one you picked.
                // The game does not show the others. Skin always has to be there, and a model without any material is more likely our fault.
                Missing.Add(name);
                if (!SkinRegex().IsMatch(name[(name.LastIndexOf('/') + 1)..]) && model.Part.Materials.Values.Any(m => PathsOf(model, m).Any(p => Read(p) is { Length: > 0 })))
                    found[i] = [Nothing];
                return;
            }

            found[i] = done.GetOrAdd(path.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase) ? path : $"{path}|{model.Slot}|{number}", _ => new Lazy<Paint[]?>(() =>
            {
                try
                {
                    return Mix(new MtrlFile(Read(path)!), model.Slot, number);
                }
                catch (Exception)
                {
                    Missing.Add(path);
                    return null;
                }
            })).Value;
        });

        foreach (var model in models)
        {
            var byMesh = new Dictionary<int, Paint[]>();
            for (var i = 0; i < work.Count; i++)
            {
                if (work[i].Model == model && found[i] is { } paint)
                    byMesh[work[i].Mesh] = paint;
            }

            var part = model.Part;
            part.Paints = byMesh.Count == 0 ? null
                : part.Meshes.Select((mesh, v) => byMesh.TryGetValue(mesh, out var p) ? p[p.Length > 1 && (part.Positions[v].X > 0f || part.SameEyes.Contains(mesh)) ? 1 : 0] : null).ToArray();
        }
    }

    /// <summary>Models only name their material. These are the places it can be, the best one first.</summary>
    private IEnumerable<string> PathsOf(Model model, string name)
    {
        var file = name[(name.LastIndexOf('/') + 1)..];
        if (SkinRegex().Match(file) is { Success: true } skin)
        {
            // Clothes bring the skin of the body they were made on. The game takes the skin of your own race there.
            var letters = skin.Groups[1].Value;
            foreach (var code in ((GenderRace)race).Dependencies().Select(r => (ushort)r))
            foreach (var body in hasOtherBody ? (string[])["b0101", "b0001"] : ["b0001"])
                yield return $"chara/human/c{code:D4}/obj/body/{body}/material/v0001/mt_c{code:D4}{body}{letters}";
        }

        if (name.StartsWith("chara/", StringComparison.OrdinalIgnoreCase))
            yield return name;
        foreach (var known in model.Known.Where(k => k.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase)))
            yield return known;

        var folder = model.GamePath[..Math.Max(0, model.GamePath.IndexOf("/model/", StringComparison.OrdinalIgnoreCase))] + "/material/";
        if (model.Slot is >= 0 and < 10 or 16)
            yield return $"{folder}v{model.Version:D4}/{file}";
        yield return folder + "v0001/" + file;
        yield return folder + file;
    }

    /// <summary>Mixes a material. Eyes give two: the right one and the left one.</summary>
    private Paint[]? Mix(MtrlFile material, int slot, int number)
    {
        var shader = material.ShaderPackage.Name;
        // Only shadow, which would be a dark patch here.
        if (shader.Contains("occlusion", StringComparison.Ordinal))
            return [Nothing];

        // Mods also take a piece away by leaving out its textures. The game then shows nothing there. Skin and faces are always there.
        if (slot is >= 0 and < 10 && shader.StartsWith("character", StringComparison.Ordinal) && LostTexture(material) is { } lost)
        {
            Missing.Add(lost);
            return [Nothing];
        }

        // Asked for beforehand, as several materials are mixed at the same time.
        var files = material.Textures.Select(t => Read(t.Path)).Where(f => f is { Length: > 80 }).ToList();
        var most = SmallestSize;
        foreach (var (size, limit) in isFull ? Full : Normal)
        {
            var needed = 11L * files.Select(f => Math.Min((int)BitConverter.ToUInt16(f!, 8), size)).DefaultIfEmpty(0).Max()
                * files.Select(f => Math.Min((int)BitConverter.ToUInt16(f!, 10), size)).DefaultIfEmpty(0).Max();
            if (Interlocked.Add(ref _memory.Used, needed) <= limit)
            {
                most = size;
                break;
            }

            Interlocked.Add(ref _memory.Used, -needed);
        }

        most = Math.Min(most, largest);
        var normal = Texture(ShpkFile.NormalSamplerId);
        var mask = Texture(ShpkFile.MaskSamplerId);
        var diffuse = Texture(ShpkFile.DiffuseSamplerId);
        if (shader.StartsWith("skin", StringComparison.Ordinal))
            return [Skin(diffuse, normal, mask, slot == 11, material.ShaderPackage.ShaderKeys.Any(k => k is { Key: 0x380CAED0, Value: 0x72E697CD }) ? GlowOf(material) : default)];
        if (shader.StartsWith("hair", StringComparison.Ordinal))
            return [Hair(material, normal, mask)];
        if (shader.StartsWith("iris", StringComparison.Ordinal))
            return diffuse == null ? null : [Iris(diffuse, normal, mask, colors.RightEye, GlowOf(material)), Iris(diffuse, normal, mask, colors.LeftEye, GlowOf(material))];
        if (shader.StartsWith("charactertattoo", StringComparison.Ordinal))
            return normal == null ? null : [Bake(normal, null, null, (_, n, _) => new Paint.Spot(new Vector4(colors.Feature, n.W), default, 0f, 0.5f, 0f, default))];
        return Cloth(material, diffuse, normal, mask, Texture(ShpkFile.IndexSamplerId), Texture(MovingSampler), slot, number) is { } cloth ? [cloth] : null;

        Pixels? Texture(uint sampler)
        {
            var at = Array.FindIndex(material.ShaderPackage.Samplers, s => s.SamplerId == sampler);
            return at < 0 || material.ShaderPackage.Samplers[at].TextureIndex >= material.Textures.Length ? null
                : Pixels.Read(Read(material.Textures[material.ShaderPackage.Samplers[at].TextureIndex].Path), most);
        }
    }

    /// <summary>The first texture a material uses that is not there, neither in a mod nor in the game.</summary>
    private string? LostTexture(MtrlFile material)
        => material.ShaderPackage.Samplers.Where(s => s.TextureIndex < material.Textures.Length).Select(s => material.Textures[s.TextureIndex].Path)
            .FirstOrDefault(path => path.Contains('/') && Read(path) is not { Length: > 0 });

    /// <summary>Goes over all places of the largest texture. The others are stretched over it.</summary>
    private static Paint Bake(Pixels? normal, Pixels? mask, Pixels? diffuse, Func<Vector4, Vector4, Vector4, Paint.Spot> mix, bool isSkin = false)
    {
        var width = Math.Max(4, Math.Max(normal?.Width ?? 0, Math.Max(mask?.Width ?? 0, diffuse?.Width ?? 0)));
        var height = Math.Max(4, Math.Max(normal?.Height ?? 0, Math.Max(mask?.Height ?? 0, diffuse?.Height ?? 0)));
        return new Paint(width, height, diffuse, normal, mask, mix) { IsSkin = isSkin };
    }

    /// <summary>How bright cloth is next to skin of the same color.</summary>
    private const float ClothLight = 0.74f;

    /// <summary>In the textures of the game green goes up, and the places of a texture count down.</summary>
    private static Vector2 BumpOf(Vector4 normal)
        => new(normal.X * 2f - 1f, 1f - normal.Y * 2f);

    /// <summary>The color a material glows in, if it says one. A color that is brighter than the picture can show keeps its tone.</summary>
    private static Vector3 GlowOf(MtrlFile material)
    {
        // The game calls it g_EmissiveColor.
        var at = material.FindConstant(0x38A64362);
        if (at < 0 || material.GetConstantValue<float>(material.ShaderPackage.Constants[at]) is not { Length: >= 3 } values)
            return default;

        var glow = Vector3.Abs(new Vector3(values[0], values[1], values[2]));
        return float.IsFinite(glow.X + glow.Y + glow.Z) ? glow / MathF.Max(1f, MathF.Max(glow.X, MathF.Max(glow.Y, glow.Z))) : default;
    }

    /// <summary>Light of its own outshines the color below it. Without this, a white eye with a yellow glow would stay white.</summary>
    private static Vector3 Below(Vector3 color, Vector3 glow)
        => color * (1f - 0.85f * MathF.Min(1f, MathF.Max(glow.X, MathF.Max(glow.Y, glow.Z))));

    /// <summary>Skin: blue of the normal texture is where the skin color goes, and on a face its alpha is where the lips are.</summary>
    /// <param name="glow">The color of what glows, such as tattoos. Only skin made for it has that, and then the alpha of the normal texture says where.</param>
    private Paint Skin(Pixels? diffuse, Pixels? normal, Pixels? mask, bool isFace, Vector3 glow)
        => Bake(normal, mask, diffuse, (d, n, m) =>
        {
            var color = new Vector3(d.X, d.Y, d.Z) * Vector3.Lerp(Vector3.One, colors.Skin, n.Z);
            var smooth = 1f - m.Y;
            var light = glow * n.W;
            if (isFace && glow == default)
                color = Vector3.Lerp(color, new Vector3(colors.Lips.X, colors.Lips.Y, colors.Lips.Z), Math.Clamp(colors.Lips.W * n.W, 0f, 1f));
            if (isWet)
                smooth = MathF.Max(smooth, 0.85f);
            return new Paint.Spot(new Vector4(Below(color, light), isFace ? d.W : 1f), BumpOf(n), isWet ? MathF.Max(m.X, 0.8f) : m.X * 0.55f, smooth, 0f, light);
        }, true);

    /// <summary>Hair, fur, brows and lashes: blue of the normal texture is where the highlights go. On a face those have the color of tattoos.</summary>
    private Paint? HairOf(Pixels? normal, Pixels? mask, bool isFace)
        => normal == null ? null : Bake(normal, mask, null, (_, n, m) => new Paint.Spot(
            new Vector4(Vector3.Lerp(colors.Hair, isFace ? colors.Feature : colors.Highlight, n.Z) * m.W, n.W), BumpOf(n), m.X * 0.6f, 1f - m.Y, 0f, default));

    private Paint Hair(MtrlFile material, Pixels? normal, Pixels? mask)
    {
        // The kind of hair, and its value for a face.
        var isFace = material.ShaderPackage.ShaderKeys.Any(k => k is { Key: 0x24826489, Value: 0x6E5B8F10 });
        return HairOf(normal, mask, isFace) ?? throw new InvalidDataException("Hair without a normal texture");
    }

    /// <summary>Eyes: blue of the mask is the iris, which gets the eye color. Red of the mask is what glows.</summary>
    private static Paint Iris(Pixels diffuse, Pixels? normal, Pixels? mask, Vector3 eye, Vector3 glow)
        => Bake(normal, mask, diffuse, (d, n, m) =>
        {
            var light = mask == null ? default : glow * m.X;
            var color = new Vector3(d.X, d.Y, d.Z) * Vector3.Lerp(Vector3.One, eye, mask == null ? 0f : m.Z);
            return new Paint.Spot(new Vector4(Below(color, light), 1f), BumpOf(n), 0.9f, 0.95f, 0f, light);
        });

    /// <summary>Clothes: a texture says which row of a table of colors every place has. Dyes change those rows.</summary>
    private Paint? Cloth(MtrlFile material, Pixels? diffuse, Pixels? normal, Pixels? mask, Pixels? index, Pixels? moving, int slot, int number)
    {
        var isOld = material.ShaderPackage.Name.StartsWith("characterlegacy", StringComparison.Ordinal) || material.Table is LegacyColorTable;
        if (material.Table != null && slot is >= 0 and < 10)
        {
            var (first, second) = colors.Stains[slot];
            StainId[] stains = [first, second];
            if (isOld && _oldDyes.Value is { } old)
                material.ApplyDye(old, stains);
            else if (!isOld && _dyes.Value is { } dyes)
                material.ApplyDye(dyes, stains);
        }

        if (material.Table == null && diffuse == null)
            return null;

        var count = material.Table?.Height ?? 0;
        var rows = new (Vector3 Color, Vector3 Shine, Vector3 Glow, float Smooth, float Metal, float Strength)[Math.Max(1, count)];
        rows[0] = (Vector3.One, Vector3.One, default, 0.4f, 0f, 0.6f);
        if (material.Table != null)
        {
            var table = ColorTable.CastOrConvert(material.Table);
            for (var i = 0; i < rows.Length; i++)
            {
                var row = table[i];
                if (colors.Advanced.TryGetValue((slot, number, i), out var dye))
                    LookColors.Apply(ref row, dye);
                // The table holds real light, and pictures the root of it.
                rows[i] = (Root((Vector3)row.DiffuseColor), Root((Vector3)row.SpecularColor), Root((Vector3)row.EmissiveColor),
                    1f - Math.Clamp(isOld ? ColorTableRow.RoughnessFromShininess((float)row.Scalar3) : (float)row.Roughness, 0f, 1f),
                    isOld ? 0f : Math.Clamp((float)row.Metalness, 0f, 1f), isOld ? Math.Clamp((float)row.Scalar7, 0f, 1f) : 1f);
            }
        }

        var least = LeastAlphaOf(material);
        var isSeeThrough = (material.ShaderPackage.Flags & SeeThroughFlag) != 0;
        var size = (Width: Math.Max(4, Most(p => p.Width)), Height: Math.Max(4, Most(p => p.Height)));
        // A limit above 1 can never be reached. Mods use that to make a whole piece see-through, such as the lenses of sunglasses.
        // Glass is meant to be looked through, but should still be there.
        var isGlass = material.ShaderPackage.Name.Contains("glass", StringComparison.Ordinal);
        return new Paint(size.Width, size.Height, (u, v) =>
        {
            var n = normal?.At(u, v) ?? new Vector4(0.5f, 0.5f, 1f, 1f);
            var m = mask?.At(u, v) ?? Vector4.One;
            var (one, other, blend) = (0, 0, 0f);
            if (count >= 32 && index != null)
            {
                // Pairs of rows, and how much of each.
                var id = index.Exact(u, v);
                one = Math.Clamp((int)MathF.Round(id.X * 15f), 0, 15) * 2;
                (other, blend) = (one + 1, 1f - id.Y);
            }
            else if (count > 0)
            {
                // Before Dawntrail: sixteen rows in the alpha of the normal texture.
                var at = Math.Clamp((normal?.Exact(u, v).W ?? 0f) * 15f, 0f, 15f);
                one = Math.Min((int)at, count - 1);
                (other, blend) = (Math.Min(one + 1, count - 1), at - one);
            }

            var (a, b) = (rows[one], rows[other]);
            var color = Vector3.Lerp(a.Color, b.Color, blend);
            if (diffuse != null)
            {
                var d = diffuse.At(u, v);
                color *= new Vector3(d.X, d.Y, d.Z);
            }

            // The game shows cloth darker than skin of the same color. Measured on screenshots of white and black clothes; metal keeps its color.
            color *= ClothLight + (1f - ClothLight) * (a.Metal + (b.Metal - a.Metal) * blend);
            // Blue of the mask is shadow in the folds.
            if (mask != null)
                color *= MathF.Sqrt(m.Z);
            var shine = Vector3.Lerp(a.Shine, b.Shine, blend);
            var strength = (a.Strength + (b.Strength - a.Strength) * blend) * Math.Max(shine.X, Math.Max(shine.Y, shine.Z)) * (mask != null ? m.X : 0.5f);
            // A moving pattern only shows in what glows. Here it stands still.
            var glow = Vector3.Lerp(a.Glow, b.Glow, blend);
            if (moving?.At(u, v) is { } pattern)
                glow *= new Vector3(pattern.X, pattern.Y, pattern.Z);
            // What glows on something see-through is still seen, such as the sparkles on contact lenses that are almost clear.
            var light = isSeeThrough && !isGlass ? MathF.Max(glow.X, MathF.Max(glow.Y, glow.Z)) : 0f;
            return new Paint.Spot(new Vector4(color, isGlass ? MathF.Max(n.Z, 0.3f) : isSeeThrough ? MathF.Max(light, least > 1f ? n.Z / least : n.Z >= least ? 1f : n.Z) : n.Z < least ? 0f : 1f), BumpOf(n), strength,
                (a.Smooth + (b.Smooth - a.Smooth) * blend) * (mask != null && !isOld ? 1f - 0.5f * m.Y : 1f), a.Metal + (b.Metal - a.Metal) * blend, glow);
        });

        int Most(Func<Pixels, int> of)
            => new[] { diffuse, normal, mask, index }.Max(p => p == null ? 0 : of(p));
    }

    /// <summary>Below this much, the game leaves a spot out. See-through materials are solid from this much on, and see-through below it.</summary>
    private static float LeastAlphaOf(MtrlFile material)
    {
        foreach (var constant in material.ShaderPackage.Constants)
        {
            if (constant.Id == LeastAlpha && constant.ByteSize >= 4 && constant.ByteOffset + 4 <= material.ShaderPackage.ShaderValues.Length)
                return BitConverter.ToSingle(material.ShaderPackage.ShaderValues, constant.ByteOffset);
        }

        return 0f;
    }

    private static Vector3 Root(Vector3 light)
        => Vector3.SquareRoot(Vector3.Clamp(light, Vector3.Zero, Vector3.One));

    [GeneratedRegex(@"^mt_c\d{4}b\d{4}(_.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinRegex();
}
