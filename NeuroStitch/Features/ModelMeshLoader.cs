using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Files;

namespace NeuroStitch.Features;

/// <summary>One model file (a face, a glove, ...) in its rest pose, plus which bones pull on each vertex.</summary>
public sealed class ViewerModelPart
{
    public string Label = string.Empty;
    public string Group = "Other";

    private string? _kind;

    /// <summary>What it really is, such as "Hair". Clothes and everything else in NeuroFit get "Body" as their <see cref="Group"/>, so the brushes work on them.</summary>
    public string Kind
        => _kind ?? Group;

    /// <summary>Lets the brushes work on all of it, and remembers what it is.</summary>
    public void MakeBrushable()
        => (_kind, Group) = (Kind, "Body");
    public Vector3[] Positions = Array.Empty<Vector3>();
    public int[] Indices = Array.Empty<int>();

    /// <summary>Which body slot this fills, such as "top" or "dwn". Taken from the end of the file name.</summary>
    public string Slot = string.Empty;

    /// <summary>Corner positions in the viewer image, refilled for every picture.</summary>
    public Vector3[] Screen = Array.Empty<Vector3>();

    /// <summary>Bone names used by this model. <see cref="InfluenceBones"/> points into this list.</summary>
    public string[] BoneNames = Array.Empty<string>();

    /// <summary>Vertex v is pulled by entries InfluenceStart[v] up to (not including) InfluenceStart[v + 1].</summary>
    public int[] InfluenceStart = Array.Empty<int>();
    public ushort[] InfluenceBones = Array.Empty<ushort>();
    public float[] InfluenceWeights = Array.Empty<float>();

    /// <summary>Where each vertex is on the texture.</summary>
    public Vector2[] Texture = Array.Empty<Vector2>();

    /// <summary>Which way each vertex faces and how its texture lies, as they are in the file.</summary>
    public Vector3[] Normals = Array.Empty<Vector3>();
    public Vector4[] Tangents = Array.Empty<Vector4>();

    /// <summary>How bright every corner is in the viewer image, from 0 to 1. See <see cref="UpdateShades"/>.</summary>
    public float[] Shades = Array.Empty<float>();

    /// <summary>A color (0 to 1) for every corner, without light, for views that color their models. Empty for plain grey.</summary>
    public Vector3[] Tones = Array.Empty<Vector3>();

    private int[]? _smooth;

    /// <summary>
    /// Finds how much every corner of <see cref="Screen"/> faces the viewer, so the surface looks round and not like flat facets.
    /// Corners in the same place count as one, also where the texture is cut, unless they face another way, such as the back of a strand of hair.
    /// </summary>
    public void UpdateShades()
    {
        PrepareShades();
        var smooth = _smooth!;
        var normals = new Vector3[Positions.Length];
        for (var i = 0; i + 2 < Indices.Length; i += 3)
        {
            var (a, b, c) = (Indices[i], Indices[i + 1], Indices[i + 2]);
            var normal = Vector3.Cross(Screen[b] - Screen[a], Screen[c] - Screen[a]);
            if (!float.IsFinite(normal.X + normal.Y + normal.Z))
                continue;

            normals[smooth[a]] += normal;
            normals[smooth[b]] += normal;
            normals[smooth[c]] += normal;
        }

        if (Shades.Length != Positions.Length)
            Shades = new float[Positions.Length];
        // Only for models that do not say themselves which way they face. See Turn.
        if (Paints != null && Normals.Length != Positions.Length)
        {
            var facing = Facing.Length == Positions.Length ? Facing : new Vector3[Positions.Length];
            for (var v = 0; v < facing.Length; v++)
                facing[v] = normals[smooth[v]] is var n && n.Length() is > 1e-9f and var far ? n / far : Vector3.UnitZ;
            Facing = facing;
        }

        for (var v = 0; v < Shades.Length; v++)
        {
            var normal = normals[smooth[v]];
            Shades[v] = normal.Length() is > 1e-9f and var length ? MathF.Abs(normal.Z) / length : 1f;
        }
    }

    /// <summary>The slow part of <see cref="UpdateShades"/>, which is only needed once.</summary>
    public void PrepareShades()
        => _smooth ??= FindSmooth();

    /// <summary>Finds corners that lie in the same place and face about the same way, so the light runs on over the cuts in the texture.</summary>
    private int[] FindSmooth()
    {
        var normals = new Vector3[Positions.Length];
        for (var i = 0; i + 2 < Indices.Length; i += 3)
        {
            var (a, b, c) = (Indices[i], Indices[i + 1], Indices[i + 2]);
            var normal = Vector3.Cross(Positions[b] - Positions[a], Positions[c] - Positions[a]);
            normals[a] += normal;
            normals[b] += normal;
            normals[c] += normal;
        }

        var smooth = new int[Positions.Length];
        var places = new Dictionary<Vector3, List<int>>();
        for (var v = 0; v < smooth.Length; v++)
        {
            if (!places.TryGetValue(Positions[v], out var there))
                places[Positions[v]] = there = new List<int>(1);

            var same = there.FindIndex(o => Vector3.Dot(normals[o], normals[v]) > 0.4f * normals[o].Length() * normals[v].Length());
            smooth[v] = same >= 0 ? there[same] : v;
            if (same < 0)
                there.Add(v);
        }

        return smooth;
    }

    private Vector2[]? _eyes;

    /// <summary>Where the iris is painted, for models with eyes. See <see cref="ModelMeshLoader.EyeTexture"/>.</summary>
    public Vector2[]? Eyes
        => Group != "Face" ? null : _eyes ??= ModelMeshLoader.EyeTexture(this);

    /// <summary>Which vertices have a skin texture, and not one of clothes.</summary>
    public bool[] IsSkin = Array.Empty<bool>();

    /// <summary>Spots that only show when the game switches to another shape of the model, and the spot each of them then takes the place of.</summary>
    public Dictionary<int, int> Twins = new();

    /// <summary>Which mesh of the file each vertex is from. Every material is a mesh of its own, so these are usually the separate garments.</summary>
    public int[] Meshes = Array.Empty<int>();

    /// <summary>The name of the material of every mesh.</summary>
    public Dictionary<int, string> Materials = new();

    /// <summary>Which number the material of every mesh has in the file. Advanced dyes are saved by it.</summary>
    public Dictionary<int, int> MaterialNumbers = new();

    /// <summary>Meshes with eyes that have the same mark on both sides, so the game gives both eyes the same color.</summary>
    public HashSet<int> SameEyes = new();

    /// <summary>For every vertex the finished surface with all its colors, or null to draw it grey.</summary>
    public Paint?[]? Paints;

    /// <summary>Which way every corner faces in the viewer image. Only filled for models with <see cref="Paints"/>.</summary>
    public Vector3[] Facing = Array.Empty<Vector3>();

    /// <summary>A color for every corner to mix into <see cref="Paints"/>, such as for a part that is pointed at. Null for none.</summary>
    public Vector3[]? Marks;

    /// <summary>For every vertex where its texture is see-through, or null if nothing is.</summary>
    public SeeThrough?[]? SeeThrough;

    /// <summary>Which of <see cref="PartNames"/> every triangle belongs to. These are the parts a mod can switch on and off.</summary>
    public int[] TriangleParts = Array.Empty<int>();

    /// <summary>The parts: how they are called in saves, how they are shown, and the attributes that switch them.</summary>
    public (string Id, string Name, string[] Attributes)[] PartNames = [];

    /// <summary>Other shapes of the model: which corners of <see cref="Indices"/> point to another vertex then.</summary>
    public Dictionary<string, List<(int Corner, int Vertex)>> Shapes = new();

    public int TriangleCount => Indices.Length / 3;

    /// <summary>
    /// Move one vertex by its bones. Bones the character does not have are skipped;
    /// if none are left, <paramref name="fallback"/> moves the vertex instead.
    /// </summary>
    public Vector3 Skin(int vertex, Matrix4x4[] palette, bool[] available, in Matrix4x4 fallback)
    {
        var position = Positions[vertex];
        var sum = Vector3.Zero;
        var total = 0f;
        var end = InfluenceStart[vertex + 1];
        for (var i = InfluenceStart[vertex]; i < end; i++)
        {
            var bone = InfluenceBones[i];
            if (!available[bone])
                continue;

            var weight = InfluenceWeights[i];
            sum += Vector3.Transform(position, palette[bone]) * weight;
            total += weight;
        }

        return total > 1e-4f ? sum / total : Vector3.Transform(position, fallback);
    }

    /// <summary>
    /// Turns the directions that are saved in the model along with its bones. The maker smoothed those by hand, mostly on faces and necks,
    /// and the game uses them too. Worked out from the triangles, the light shows hard shadows there.
    /// </summary>
    public void Turn(int vertex, Matrix4x4[] palette, bool[] available, in Matrix4x4 fallback)
    {
        var sum = Vector3.Zero;
        for (var i = InfluenceStart[vertex]; i < InfluenceStart[vertex + 1]; i++)
        {
            if (available[InfluenceBones[i]])
                sum += Vector3.TransformNormal(Normals[vertex], palette[InfluenceBones[i]]) * InfluenceWeights[i];
        }

        if (!(sum.Length() > 1e-9f))
            sum = Vector3.TransformNormal(Normals[vertex], fallback);
        Facing[vertex] = sum.Length() is > 1e-9f and var length && float.IsFinite(length) ? sum / length : Vector3.UnitZ;
    }

    /// <summary>The same as the other Skin, for single vertices. Null if the character has none of the vertex's bones.</summary>
    public Vector3? Skin(int vertex, IReadOnlyDictionary<string, Matrix4x4> bones)
    {
        var sum = Vector3.Zero;
        var total = 0f;
        for (var i = InfluenceStart[vertex]; i < InfluenceStart[vertex + 1]; i++)
        {
            if (!bones.TryGetValue(BoneNames[InfluenceBones[i]], out var bone))
                continue;

            sum += Vector3.Transform(Positions[vertex], bone) * InfluenceWeights[i];
            total += InfluenceWeights[i];
        }

        return total > 1e-4f ? sum / total : null;
    }
}

/// <summary>The point on a model where a bone's dot is shown: a vertex, or a place between three of them.</summary>
public readonly record struct SkinPoint(ViewerModelPart Part, int Vertex, int Second = -1, int Third = -1, float SecondShare = 0f, float ThirdShare = 0f)
{
    /// <summary>Where it is now. Null if the character has none of the bones.</summary>
    public Vector3? At(IReadOnlyDictionary<string, Matrix4x4> bones)
    {
        if (Part.Skin(Vertex, bones) is not { } first || Second < 0)
            return Part.Skin(Vertex, bones);

        return Part.Skin(Second, bones) is { } second && Part.Skin(Third, bones) is { } third
            ? first + (second - first) * SecondShare + (third - first) * ThirdShare
            : first;
    }
}

public static partial class ModelMeshLoader
{
    private static readonly string[] BaseBodySlots = ["top", "glv", "dwn", "sho"];

    public const string RacialDeformerPath = "chara/xls/bonedeformer/human.pbd";

    /// <summary>
    /// The undressed body. The game has no separate body model: skin is part of each piece of clothing,
    /// and an undressed character simply wears clothing set 0. Races without their own files borrow another race's.
    /// </summary>
    /// <param name="findFile">Turns a game path into the file to use, or null if it does not exist.</param>
    public static List<(string Resolved, string GamePath)> FindBaseBody(ushort race, Func<string, string?> findFile)
    {
        var found = new List<(string, string)>();
        if (race == 0)
            return found;

        foreach (var slot in BaseBodySlots)
        {
            foreach (var candidate in ((GenderRace)race).Dependencies())
            {
                var gamePath = $"chara/equipment/e0000/model/c{(ushort)candidate:D4}e0000_{slot}.mdl";
                if (findFile(gamePath) is not { } resolved)
                    continue;

                found.Add((resolved, gamePath));
                break;
            }
        }

        return found;
    }

    /// <param name="entries">The model files the character wears.</param>
    /// <param name="baseBody">The undressed body, from <see cref="FindBaseBody"/>.</param>
    /// <param name="readFile">Reads a file, given its resolved path and its game path.</param>
    /// <param name="deformerPath">Resolved path of human.pbd, the file that fits models to other races.</param>
    /// <param name="race">Race code of the skeleton, such as 801. 0 if the character is not a human.</param>
    /// <param name="boneParents">Parent of each bone, by name.</param>
    /// <param name="files">Every file the character uses, by game path. With it, lashes and hair are see-through where their texture is.</param>
    public static (List<ViewerModelPart> Parts, string Status) Load(IEnumerable<(string Resolved, string GamePath)> entries,
        IReadOnlyList<(string Resolved, string GamePath)> baseBody,
        Func<string, string, byte[]?> readFile, string deformerPath, ushort race, IReadOnlyDictionary<string, string> boneParents,
        IReadOnlyDictionary<string, string>? files = null)
    {
        var parts = new List<ViewerModelPart>();
        var failures = new List<string>();
        var refitted = 0;

        PbdFile? pbd = null;
        if (race != 0)
        {
            try
            {
                if (readFile(deformerPath, RacialDeformerPath) is { Length: > 0 } pbdBytes)
                    pbd = new PbdFile(pbdBytes);
            }
            catch (Exception ex)
            {
                failures.Add($"human.pbd: {ex.GetType().Name}");
            }
        }

        var bodyPaths = baseBody.Select(e => e.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (resolved, gamePath) in baseBody.Concat(entries.Where(e => !bodyPaths.Contains(e.GamePath) && !HelperModelRegex().IsMatch(e.GamePath))))
        {
            var name = Path.GetFileName(gamePath);
            try
            {
                var bytes = readFile(resolved, gamePath);
                if (bytes == null || bytes.Length == 0)
                {
                    failures.Add($"{name}: file could not be read");
                    continue;
                }

                // The undressed set still wears sandals; leave those out. Its underwear stays, because there is no skin beneath it.
                var barefoot = bodyPaths.Contains(gamePath) && gamePath.EndsWith("_sho.mdl", StringComparison.OrdinalIgnoreCase);
                var part = ReadModel(bytes, gamePath, barefoot, shown: ShownNow(resolved));
                if (part == null)
                {
                    failures.Add($"{name}: no readable meshes");
                    continue;
                }

                if (bodyPaths.Contains(gamePath))
                    part.Group = "Body";

                if (race != 0 && ModelRace(gamePath) is var modelRace && modelRace != 0 && modelRace != race)
                {
                    if (pbd != null && GetDeformers(pbd, race, modelRace) is { } deformers)
                    {
                        Refit(part, deformers, boneParents);
                        refitted++;
                    }
                    else
                    {
                        failures.Add($"{name}: could not be fitted to your race");
                    }
                }

                if (part.Group == "Face")
                    HideEyeShadow(part);
                if (files != null && part.Group is ("Face" or "Hair" or "Ear" or "Tail"))
                    SeeThrough.Apply(part, gamePath, files, readFile);
                parts.Add(part);
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.GetType().Name}");
            }
        }

        if (files != null)
            System.Threading.Tasks.Parallel.ForEach(parts, p => p.PrepareShades());
        parts = parts.OrderBy(p => p.Group).ThenBy(p => p.Label).ToList();
        var status = $"{parts.Count} models, {parts.Sum(p => p.TriangleCount)} triangles.";
        if (refitted > 0)
            status += $" {refitted} fitted to your race.";
        if (failures.Count > 0)
            status += $" {failures.Count} problems (first: {failures[0]}).";
        return (parts, status);
    }

    /// <summary>
    /// Where to show the dot of each face bone: on the skin it moves, in the neutral pose.
    /// The bones themselves can sit much deeper. All eyelid bones, for example, turn around the middle of the eyeball.
    /// </summary>
    public static Dictionary<string, SkinPoint> FindFaceDots(IEnumerable<ViewerModelPart> parts, IReadOnlyDictionary<string, string> boneParents)
    {
        // Which vertices each bone moves, and how strongly.
        var moved = new Dictionary<string, List<(SkinPoint Point, Vector3 Position, float Weight)>>();
        foreach (var part in parts.Where(p => p.Group == "Face"))
        {
            // Only what is drawn, or a dot could end up on something hidden.
            var drawn = Enumerable.Range(0, part.Indices.Length / 3).Where(t => part.Indices[t * 3] != part.Indices[t * 3 + 1])
                .SelectMany(t => new[] { part.Indices[t * 3], part.Indices[t * 3 + 1], part.Indices[t * 3 + 2] }).Distinct();
            foreach (var v in drawn)
            {
                for (var i = part.InfluenceStart[v]; i < part.InfluenceStart[v + 1]; i++)
                {
                    var name = part.BoneNames[part.InfluenceBones[i]];
                    if (!name.StartsWith("j_f_", StringComparison.Ordinal))
                        continue;

                    if (!moved.TryGetValue(name, out var list))
                        moved[name] = list = new List<(SkinPoint, Vector3, float)>();
                    list.Add((new SkinPoint(part, v), part.Positions[v], part.InfluenceWeights[i]));
                }
            }
        }

        // The skin of the face is by far the largest piece. Lashes, teeth and piercings move with the same bones, but are not where one looks for them.
        var faceSkin = new Dictionary<ViewerModelPart, (int[] Triangles, HashSet<int> Spots)>();
        foreach (var part in moved.Values.SelectMany(m => m).Select(m => m.Point.Part).Distinct())
        {
            var largest = Pieces(part, _ => true).MaxBy(p => p.Sum(t => Vector3.Cross(part.Positions[part.Indices[t * 3 + 1]] - part.Positions[part.Indices[t * 3]],
                part.Positions[part.Indices[t * 3 + 2]] - part.Positions[part.Indices[t * 3]]).Length()))!.ToArray();
            faceSkin[part] = (largest, largest.SelectMany(t => new[] { part.Indices[t * 3], part.Indices[t * 3 + 1], part.Indices[t * 3 + 2] }).ToHashSet());
        }

        var dots = new Dictionary<string, SkinPoint>();
        foreach (var bone in boneParents.Keys.OrderBy(b => b, StringComparer.Ordinal))
        {
            // These two carry the whole face and the whole jaw, so there is no single spot for them.
            if (!bone.StartsWith("j_f_", StringComparison.Ordinal) || bone is "j_f_face" or "j_f_ago")
                continue;

            // A bone without skin of its own, such as the whole eyelid, uses the skin of the bones below it.
            if (!moved.TryGetValue(bone, out var skin))
                skin = moved.Where(m => IsBelow(m.Key, bone, boneParents)).SelectMany(m => m.Value).ToList();
            if (skin.Count == 0)
                continue;

            var onFace = skin.Where(s => faceSkin[s.Point.Part].Spots.Contains(s.Point.Vertex)).ToList();
            if (onFace.Count > 0 && onFace.Max(s => s.Weight) > 0.25f)
                skin = onFace;

            var sum = Vector3.Zero;
            var total = 0f;
            foreach (var (_, position, weight) in skin)
            {
                sum += position * (weight * weight);
                total += weight * weight;
            }

            // The middle of a curved patch lies under the skin. Pick the closest real vertex, mostly as seen from the front.
            var middle = sum / total;
            var strong = skin.Max(s => s.Weight) * 0.5f;
            if (bone.StartsWith(IrisBone, StringComparison.Ordinal) && FindPupil(skin[0].Point.Part, bone) is { } pupil)
            {
                dots[bone] = pupil;
                continue;
            }

            // The right side follows the left one, so a pair always looks like a pair. The order of the names puts left first.
            var paired = bone.EndsWith("_r", StringComparison.Ordinal) && dots.ContainsKey(bone[..^1] + "l");
            if (paired && dots[bone[..^1] + "l"] is var other)
                middle = other.Part.Positions[other.Vertex] * new Vector3(-1f, 1f, 1f);

            var near = skin.Where(s => s.Weight >= (paired ? strong * 0.5f : strong))
                .OrderBy(s => ((s.Position - middle) * new Vector3(1f, 1f, 0.3f)).LengthSquared() - s.Position.Z * 1e-5f).Take(60).ToList();

            // Lips also move skin inside the mouth. One that can be seen goes first, if it is not much further.
            var best = near.FirstOrDefault(s => !faceSkin[s.Point.Part].Triangles.Any(t => IsInFront(s.Point.Part, t, s.Position)));
            dots[bone] = best.Point.Part != null && Vector3.Distance(best.Position, near[0].Position) < 0.01f ? best.Point : near[0].Point;
        }

        return dots;
    }

    private const string IrisBone = "j_f_eyepuru";

    /// <summary>
    /// Faces have a thin shell just in front of each eye, for the shadow of the eyelids. The game shows hardly anything of it,
    /// but drawn without its texture it covers the whole eye. Its triangles are made empty, so everything else keeps its number.
    /// </summary>
    public static void HideEyeShadow(ViewerModelPart part)
    {
        const float close = 0.008f;
        var texture = EyeTexture(part);
        var eye = part.Indices.Distinct().Where(v => !float.IsNaN(texture[v].X)).ToArray();
        if (eye.Length == 0)
            return;

        var tree = new PointTree(eye.Select(v => part.Positions[v]).ToArray());
        var pupils = new[] { "_l", "_r" }.Select(side => FindPupil(part, IrisBone + side)).OfType<SkinPoint>()
            .Select(p => part.Positions[p.Vertex] + (part.Positions[p.Second] - part.Positions[p.Vertex]) * p.SecondShare + (part.Positions[p.Third] - part.Positions[p.Vertex]) * p.ThirdShare).ToArray();

        // Made once, outside the loop: stackalloc in a loop keeps taking stack until the method ends.
        Span<int> near = stackalloc int[1];
        Span<float> square = stackalloc float[1];
        foreach (var shell in Pieces(part, t => float.IsNaN(texture[part.Indices[t * 3]].X)))
        {
            var corners = shell.SelectMany(t => new[] { part.Indices[t * 3], part.Indices[t * 3 + 1], part.Indices[t * 3 + 2] }).Distinct().Select(v => part.Positions[v]).ToArray();
            if (corners.Length > 3000 || !pupils.Any(p => shell.Any(t => IsInFront(part, t, p))))
                continue;

            var beside = 0;
            foreach (var corner in corners)
                beside += tree.Nearest(corner, close, near, square) > 0 ? 1 : 0;
            if (beside < corners.Length * 0.6f)
                continue;

            foreach (var t in shell)
                part.Indices[t * 3 + 1] = part.Indices[t * 3 + 2] = part.Indices[t * 3];
        }
    }

    /// <summary>
    /// The triangles in separate pieces. Those that share a corner, or have one in the same place, belong together.
    /// Other materials are other pieces, also where they touch: lashes and the shadow of the eye begin right at the eyelid.
    /// </summary>
    private static IEnumerable<IGrouping<(int Mesh, Vector3 Place), int>> Pieces(ViewerModelPart part, Func<int, bool> which)
    {
        var group = new Dictionary<(int Mesh, Vector3 Place), (int Mesh, Vector3 Place)>();
        (int Mesh, Vector3 Place) Top(int corner)
        {
            var place = (part.Meshes[part.Indices[corner]], part.Positions[part.Indices[corner]]);
            // Equals and not !=: a broken corner (NaN) is never the same as itself with !=, and this would go on forever.
            while (group.TryGetValue(place, out var next) && !next.Equals(place))
                place = next;
            return place;
        }

        var triangles = Enumerable.Range(0, part.Indices.Length / 3).Where(t => part.Indices[t * 3] != part.Indices[t * 3 + 1] && which(t)).ToArray();
        foreach (var t in triangles)
        {
            var first = Top(t * 3);
            group.TryAdd(first, first);
            for (var c = 1; c < 3; c++)
                group[Top(t * 3 + c)] = first;
        }

        return triangles.GroupBy(t => Top(t * 3)).ToList();
    }

    /// <summary>Whether a triangle covers a place, seen from straight ahead.</summary>
    private static bool IsInFront(ViewerModelPart part, int t, Vector3 place)
    {
        var (a, b, c) = (part.Positions[part.Indices[t * 3]], part.Positions[part.Indices[t * 3 + 1]], part.Positions[part.Indices[t * 3 + 2]]);
        var size = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(size) < 1e-12f)
            return false;

        var second = ((place.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (place.Y - a.Y)) / size;
        var third = ((b.X - a.X) * (place.Y - a.Y) - (place.X - a.X) * (b.Y - a.Y)) / size;
        return second >= 0f && third >= 0f && second + third <= 1f && a.Z + (b.Z - a.Z) * second + (c.Z - a.Z) * third > place.Z + 0.0005f;
    }

    /// <summary>The eye is one round shell, and the iris is only painted on it: in the middle of the texture, not of the shell.</summary>
    private static SkinPoint? FindPupil(ViewerModelPart part, string bone)
    {
        var middle = new Vector2(0.5f);
        var eye = EyeTexture(part, bone);
        for (var t = 0; t + 2 < part.Indices.Length; t += 3)
        {
            var (a, b, c) = (part.Indices[t], part.Indices[t + 1], part.Indices[t + 2]);
            var (toB, toC, toMiddle) = (eye[b] - eye[a], eye[c] - eye[a], middle - eye[a]);
            var size = toB.X * toC.Y - toC.X * toB.Y;
            if (!(MathF.Abs(size) > 1e-9f))
                continue;

            var second = (toMiddle.X * toC.Y - toC.X * toMiddle.Y) / size;
            var third = (toB.X * toMiddle.Y - toMiddle.X * toB.Y) / size;
            if (second >= -0.001f && third >= -0.001f && second + third <= 1.001f)
                return new SkinPoint(part, a, b, c, second, third);
        }

        return null;
    }

    /// <summary>The place on the eye texture for every vertex that moves with an iris, and NaN for all others.</summary>
    /// <param name="bone">Only this iris, or the start of the name for both.</param>
    public static Vector2[] EyeTexture(ViewerModelPart part, string bone = IrisBone)
    {
        var places = new Vector2[part.Positions.Length];
        for (var v = 0; v < places.Length; v++)
        {
            var weight = 0f;
            for (var i = part.InfluenceStart[v]; i < part.InfluenceStart[v + 1]; i++)
            {
                if (part.BoneNames[part.InfluenceBones[i]].StartsWith(bone, StringComparison.Ordinal))
                    weight += part.InfluenceWeights[i];
            }

            places[v] = weight > 0.5f && v < part.Texture.Length ? part.Texture[v] - new Vector2(MathF.Floor(part.Texture[v].X), MathF.Floor(part.Texture[v].Y)) : new Vector2(float.NaN);
        }

        return places;
    }

    /// <summary>
    /// The same for the breasts and collarbones, which the game puts deep inside the chest, close to the spine.
    /// Both breast bones get the center of the breast: a body uses one or the other, and clicking again switches between them.
    /// </summary>
    public static Dictionary<string, SkinPoint> FindChestDots(IEnumerable<ViewerModelPart> parts)
    {
        var body = parts.Where(p => p.Group == "Body").ToList();
        var dots = new Dictionary<string, SkinPoint>();
        foreach (var side in new[] { "_l", "_r" })
        {
            AddCollarboneDot(body, "j_sako" + side, dots);
            AddBreastDots(body, "j_mune" + side, "iv_c_mune" + side, dots);
        }

        return dots;
    }

    /// <summary>Puts the dot of a collarbone on the skin it moves, as the bone itself lies deep in the body.</summary>
    private static void AddCollarboneDot(List<ViewerModelPart> body, string bone, Dictionary<string, SkinPoint> dots)
    {
        var skin = new List<SkinPatch>();
        foreach (var part in body)
            AddSkinPatches(part, [bone], skin);

        if (skin.Count == 0)
            return;

        var strong = skin.Max(s => s.Weight) * 0.5f;
        skin.RemoveAll(s => s.Weight < strong);
        var middle = skin.Aggregate(Vector3.Zero, (sum, s) => sum + s.Position * s.Weight) / skin.Sum(s => s.Weight);

        // Straight in front of the middle: of the skin around that line, the part furthest forward.
        float FromMiddle(Vector3 position)
            => new Vector2(position.X - middle.X, position.Y - middle.Y).Length();

        var around = skin.Min(s => FromMiddle(s.Position)) + 0.01f;
        dots[bone] = skin.Where(s => FromMiddle(s.Position) <= around).MaxBy(s => s.Position.Z).Point;
    }

    /// <summary>Puts the dots of the two bones of a breast on the skin, apart from each other.</summary>
    private static void AddBreastDots(List<ViewerModelPart> body, string own, string extra, Dictionary<string, SkinPoint> dots)
    {
        // Every body mod divides this skin differently between the two bones, so look at what they move together.
        var skin = new List<SkinPatch>();
        foreach (var part in body)
            AddSkinPatches(part, [own, extra], skin);

        if (skin.Count == 0)
            return;

        // Chains, piercings and the like are small separate pieces. They are not the skin the dot belongs on.
        var largest = skin.GroupBy(s => (s.Point.Part, s.Piece)).MaxBy(g => g.Sum(s => s.Area))!.Key;
        skin.RemoveAll(s => (s.Point.Part, s.Piece) != largest);

        var strong = skin.Max(s => s.Weight) * 0.5f;
        skin.RemoveAll(s => s.Weight < strong);

        // By surface and not by number of points, as a detailed spot has many more points than the smooth skin around it.
        var total = skin.Sum(s => s.Area);
        if (total <= 0f)
            return;

        var middle = skin.Aggregate(Vector3.Zero, (sum, s) => sum + s.Position * s.Area) / total;
        var facing = skin.Aggregate(Vector3.Zero, (sum, s) => sum + s.Normal);
        if (facing.LengthSquared() < 1e-12f)
            facing = Vector3.UnitZ;
        facing = Vector3.Normalize(facing.Z < 0f ? -facing : facing);

        // From the middle along the way the skin faces, to the point furthest out.
        var front = Outermost(skin, middle, facing, 0.005f);
        dots[own] = front.Point;
        dots[extra] = front.Point;
    }

    /// <summary>The bones that really move some skin of these models. Body mods leave out many of the bones a character has.</summary>
    public static HashSet<string> FindUsedBones(IEnumerable<ViewerModelPart> parts)
    {
        var used = new HashSet<string>();
        foreach (var part in parts)
        {
            for (var i = 0; i < part.InfluenceBones.Length; i++)
            {
                if (part.InfluenceWeights[i] > 0f)
                    used.Add(part.BoneNames[part.InfluenceBones[i]]);
            }
        }

        return used;
    }

    /// <summary>One vertex with its share of the surface around it. Piece tells separate parts of a model apart.</summary>
    private readonly record struct SkinPatch(SkinPoint Point, Vector3 Position, float Weight, float Area, Vector3 Normal, int Piece);

    /// <summary>The piece of skin that sticks out the furthest in a direction, close to the line from a place.</summary>
    private static SkinPatch Outermost(List<SkinPatch> skin, Vector3 from, Vector3 direction, float margin)
    {
        float FromLine(Vector3 position)
            => Vector3.Cross(position - from, direction).Length();

        // Only the side that faces the same way, not the back of a piece with two sides.
        var facing = skin.Where(s => Vector3.Dot(s.Normal, direction) > 0f).ToList();
        if (facing.Count == 0)
            facing = skin;

        var around = facing.Min(s => FromLine(s.Position)) + margin;
        return facing.Where(s => FromLine(s.Position) <= around).MaxBy(s => Vector3.Dot(s.Position, direction));
    }

    /// <summary>Collects the skin that some bones pull on, with how hard they do.</summary>
    private static void AddSkinPatches(ViewerModelPart part, string[] bones, List<SkinPatch> patches)
    {
        if (!part.BoneNames.Any(bones.Contains))
            return;

        // Models repeat a vertex where the texture is cut. Join those by place, so one piece of skin stays one piece.
        var count = part.Positions.Length;
        var piece = new int[count];
        var byPlace = new Dictionary<(int, int, int), int>();
        for (var v = 0; v < count; v++)
        {
            var place = part.Positions[v] * 20000f;
            var key = ((int)MathF.Round(place.X), (int)MathF.Round(place.Y), (int)MathF.Round(place.Z));
            byPlace.TryAdd(key, v);
            piece[v] = byPlace[key];
        }

        int Root(int v)
        {
            while (piece[v] != v)
                v = piece[v] = piece[piece[v]];
            return v;
        }

        var normals = new Vector3[count];
        var areas = new float[count];
        for (var i = 0; i + 2 < part.Indices.Length; i += 3)
        {
            var (a, b, c) = (part.Indices[i], part.Indices[i + 1], part.Indices[i + 2]);
            var normal = Vector3.Cross(part.Positions[b] - part.Positions[a], part.Positions[c] - part.Positions[a]) / 6f;
            var area = normal.Length();
            foreach (var v in (ReadOnlySpan<int>)[a, b, c])
            {
                normals[v] += normal;
                areas[v] += area;
            }

            piece[Root(b)] = Root(a);
            piece[Root(c)] = Root(a);
        }

        for (var v = 0; v < count; v++)
        {
            var weight = 0f;
            for (var i = part.InfluenceStart[v]; i < part.InfluenceStart[v + 1]; i++)
            {
                if (bones.Contains(part.BoneNames[part.InfluenceBones[i]]))
                    weight += part.InfluenceWeights[i];
            }

            if (weight > 0f)
                patches.Add(new SkinPatch(new SkinPoint(part, v), part.Positions[v], weight, areas[v], normals[v], Root(v)));
        }
    }

    /// <summary>Whether a bone hangs on another one, directly or with others in between.</summary>
    private static bool IsBelow(string bone, string ancestor, IReadOnlyDictionary<string, string> boneParents)
    {
        for (var depth = 0; depth < 64 && boneParents.TryGetValue(bone, out var parent); depth++)
        {
            if (parent == ancestor)
                return true;

            bone = parent;
        }

        return false;
    }

    /// <summary>The race a model was made for, read from the cXXXX in its file name.</summary>
    public static ushort ModelRace(string gamePath)
    {
        var match = RaceRegex().Match(Path.GetFileName(gamePath));
        return match.Success ? ushort.Parse(match.Groups[1].ValueSpan) : (ushort)0;
    }

    [GeneratedRegex(@"^c(\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex RaceRegex();

    // Helper models every player character carries next to the real ones:
    // 3 is a rough copy of the whole body and head, about 500 triangles, which would cover the real face.
    // 2 and 5 to 8 are thin strips over the seams at the neck, waist, wrists and ankles. They stick out of body mods,
    // and the bare body has no gaps there for them to cover.
    [GeneratedRegex(@"^chara/human/c\d{4}/obj/body/b000[235678]/", RegexOptions.IgnoreCase)]
    private static partial Regex HelperModelRegex();

    /// <summary>Flat see-through cards that lie on the skin, such as body hair.</summary>
    internal static bool IsSkinCard(string material)
        => SkinRegex().IsMatch(material) && SeeThroughRegex().IsMatch(material);

    [GeneratedRegex(@"mt_c\d{4}b\d{4}", RegexOptions.IgnoreCase)]
    private static partial Regex SkinRegex();

    /// <summary>The steps from the model's race to the skeleton's race, in the order they are applied.</summary>
    public static List<RacialDeformer>? GetDeformers(PbdFile pbd, ushort skeletonRace, ushort modelRace)
    {
        var steps = new List<RacialDeformer>();
        try
        {
            var current = pbd[(GenderRace)skeletonRace];
            while (current.GenderRace != (GenderRace)modelRace)
            {
                steps.Add(current.RacialDeformer);
                if (steps.Count > 16)
                    return null;

                current = pbd.GetParent(current);
            }
        }
        catch (Exception)
        {
            // The model's race is not an ancestor of the skeleton's race.
            return null;
        }

        steps.Reverse();
        return steps;
    }

    /// <summary>Changes a loaded model from one race to another, with the steps the game itself uses for that.</summary>
    public static void Refit(ViewerModelPart part, List<RacialDeformer> steps, IReadOnlyDictionary<string, string> boneParents)
    {
        foreach (var step in steps)
        {
            if (step.IsEmpty)
                continue;

            var matrices = part.BoneNames.Select(name => FindDeformer(step, name, boneParents)).ToArray();
            for (var v = 0; v < part.Positions.Length; v++)
            {
                var start = part.InfluenceStart[v];
                var end = part.InfluenceStart[v + 1];
                if (start == end)
                    continue;

                var sum = Vector3.Zero;
                for (var i = start; i < end; i++)
                    sum += matrices[part.InfluenceBones[i]].Apply(part.Positions[v]) * part.InfluenceWeights[i];

                part.Positions[v] = sum;
            }
        }
    }

    // Bones missing from the race file (mostly from mods) follow their closest listed parent.
    private static TransformMatrix FindDeformer(RacialDeformer step, string bone, IReadOnlyDictionary<string, string> boneParents)
    {
        for (var depth = 0; depth < 64; depth++)
        {
            if (step.DeformMatrices.TryGetValue(bone, out var matrix))
                return matrix;

            if (!boneParents.TryGetValue(bone, out var parent) || parent == bone)
                break;

            bone = parent;
        }

        return TransformMatrix.Identity;
    }

    [GeneratedRegex(@"piercing|pube|pubic", RegexOptions.IgnoreCase)]
    private static partial Regex SeeThroughRegex();

    [GeneratedRegex(@"^atr_[a-z]v_([a-j])$", RegexOptions.IgnoreCase)]
    private static partial Regex AttributeRegex();

    /// <param name="withoutSkin">Leave out the body that clothes bring along, unless there is nothing else.</param>
    /// <param name="attributes">Which switchable parts are on, one bit each, or null for all.</param>
    /// <param name="strict">With <paramref name="skinOnly"/>: nothing at all if the model has no skin.</param>
    /// <summary>Which parts of each model the game shows now, by file. Set on the main thread before loading; see <see cref="BoneSkeletonReader.ShownParts"/>.</summary>
    public static Dictionary<string, uint> Shown = new();

    /// <summary>The same for a file on disk and for one in the game.</summary>
    public static string FileKey(string path)
        => path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>Which parts of a model the game shows now, one bit for each. Null if that is not known.</summary>
    public static uint? ShownNow(string resolved)
    {
        var shown = Shown;
        var key = FileKey(resolved);
        if (shown.TryGetValue(key, out var mask))
            return mask;

        // Files of mods can be named with a drive in front.
        // Not for files of the game itself: a mod often keeps its files under the same names, and those have other parts.
        if (key.StartsWith("chara/", StringComparison.Ordinal))
            return null;

        foreach (var (file, bits) in shown)
        {
            if (file.StartsWith("chara/", StringComparison.Ordinal))
                continue;

            if (key.EndsWith(file, StringComparison.Ordinal) || file.EndsWith(key, StringComparison.Ordinal))
                return bits;
        }

        return null;
    }

    /// <param name="shown">Which attributes the game has on for this model, one bit for each attribute in the file. Parts that need one that is off are left out.</param>
    public static ViewerModelPart? ReadModel(byte[] bytes, string gamePath, bool skinOnly = false, bool withoutSkin = false, ushort? attributes = null, bool strict = false, uint? shown = null)
    {
        var mdl = new MdlFile(bytes);
        if (!mdl.Valid || mdl.LodCount == 0 || mdl.Lods.Length == 0)
            return null;

        var data = mdl.RemainingData;
        var lod = mdl.Lods[0];
        var positions = new List<Vector3>();
        var indices = new List<int>();
        var texture = new List<Vector2>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var skin = new List<bool>();
        var influenceStart = new List<int> { 0 };
        var influenceBones = new List<ushort>();
        var influenceWeights = new List<float>();
        var twins = new Dictionary<int, int>();
        var meshes = new List<int>();
        var triangleParts = new List<int>();
        var partNames = new List<(string, string, string[])>();
        var shapes = new Dictionary<string, List<(int, int)>>();

        int first = lod.MeshIndex;
        var last = Math.Min(first + lod.MeshCount, Math.Min(mdl.Meshes.Length, mdl.VertexDeclarations.Length));

        // Skin materials carry a body number, such as mt_c0201b0001_a. Mods may name theirs differently, so keep all if none match.
        bool IsSkin(int m) => mdl.Meshes[m].MaterialIndex < mdl.Materials.Length && SkinRegex().IsMatch(mdl.Materials[mdl.Meshes[m].MaterialIndex]);
        skinOnly = skinOnly && strict || skinOnly && Enumerable.Range(first, Math.Max(0, last - first)).Any(IsSkin);
        withoutSkin = withoutSkin && Enumerable.Range(first, Math.Max(0, last - first)).Any(m => !IsSkin(m));

        uint off = 0;
        if (shown is { } live)
            off |= ~live & (mdl.Attributes.Length >= 32 ? uint.MaxValue : (1u << mdl.Attributes.Length) - 1);
        for (var i = 0; attributes is { } on && i < Math.Min(mdl.Attributes.Length, 32); i++)
        {
            if (AttributeRegex().Match(mdl.Attributes[i]) is not { Success: true } match)
                continue;

            // The parts picked here count, also when the game has not drawn the character again yet.
            off &= ~(1u << i);
            if ((on >> (char.ToLowerInvariant(match.Groups[1].Value[0]) - 'a') & 1) == 0)
                off |= 1u << i;
        }

        // Body mods carry every piercing style at once, and flat cards for body hair just above the skin. Both are mostly see-through by their texture,
        // which the viewer does not read: they would show as solid patches with jagged edges. In the game they still follow the skin around them.
        bool IsSeeThrough(int m) => mdl.Meshes[m].MaterialIndex < mdl.Materials.Length && SeeThroughRegex().IsMatch(mdl.Materials[mdl.Meshes[m].MaterialIndex]);
        for (var m = first; m < last; m++)
        {
            if (IsSeeThrough(m) || skinOnly && !IsSkin(m) || withoutSkin && IsSkin(m))
                continue;

            var mesh = mdl.Meshes[m];
            if (mesh.VertexCount == 0 || mesh.IndexCount < 3)
                continue;

            if (FindElement(mdl, m, MdlFile.VertexUsage.Position) is not { } position)
                continue;

            var indexCount = (int)(mesh.IndexCount / 3 * 3);
            var indexBase = mdl.IndexOffset[0] + 2L * mesh.StartIndex;
            if (position.Size < 8 || !position.Fits(data, mesh.VertexCount) || indexBase + 2L * indexCount > data.Length)
                continue;

            var triangles = new int[indexCount];
            var valid = true;
            for (var i = 0; i < indexCount && valid; i++)
            {
                triangles[i] = BitConverter.ToUInt16(data, (int)(indexBase + 2L * i));
                valid = triangles[i] < mesh.VertexCount;
            }

            var local = new Vector3[mesh.VertexCount];
            for (var v = 0; v < local.Length && valid; v++)
            {
                var at = position.At(v);
                local[v] = position.Type == MdlFile.VertexType.Half4
                    ? new Vector3((float)BitConverter.ToHalf(data, at), (float)BitConverter.ToHalf(data, at + 2), (float)BitConverter.ToHalf(data, at + 4))
                    : new Vector3(BitConverter.ToSingle(data, at), BitConverter.ToSingle(data, at + 4), BitConverter.ToSingle(data, at + 8));
                valid = float.IsFinite(local[v].LengthSquared()) && local[v].LengthSquared() < 10000f;
            }

            if (!valid)
                continue;

            var baseVertex = positions.Count;
            positions.AddRange(local);
            meshes.AddRange(Enumerable.Repeat(m, local.Length));
            skin.AddRange(Enumerable.Repeat(IsSkin(m), local.Length));
            var uv = FindElement(mdl, m, MdlFile.VertexUsage.UV) is { } element && element.Fits(data, mesh.VertexCount) ? element : (Element?)null;
            texture.AddRange(Enumerable.Range(0, local.Length).Select(v => uv is { } at ? ReadTexture(data, at.At(v), at.Type) : new Vector2(float.NaN)));
            var facing = FindElement(mdl, m, MdlFile.VertexUsage.Normal) is { } n && n.Fits(data, mesh.VertexCount) ? n : (Element?)null;
            var along = FindElement(mdl, m, MdlFile.VertexUsage.Tangent1) is { Type: MdlFile.VertexType.NByte4 } t1 && t1.Fits(data, mesh.VertexCount) ? t1 : (Element?)null;
            for (var v = 0; v < local.Length; v++)
            {
                normals.Add(facing is { } at ? ReadDirection(data, at.At(v), at.Type) : Vector3.Zero);
                tangents.Add(along is { } on ? new Vector4(ReadDirection(data, on.At(v), on.Type), data[on.At(v) + 3] * (2f / 255f) - 1f) : Vector4.Zero);
            }

            var hidden = off == 0 ? [] : Enumerable.Range(mesh.SubMeshIndex, mesh.SubMeshCount).Where(s => s < mdl.SubMeshes.Length)
                .Select(s => mdl.SubMeshes[s]).Where(s => (s.AttributeIndexMask & off) != 0)
                .Select(s => (Start: (long)s.IndexOffset - mesh.StartIndex, End: (long)s.IndexOffset - mesh.StartIndex + s.IndexCount)).ToArray();
            var subs = PartsOf(mdl, m);
            // Which part every triangle is in, found once: a tail split into ears and tail can have many small ranges.
            var partOfTriangle = new int[triangles.Length / 3];
            Array.Fill(partOfTriangle, partNames.Count);
            for (var p = 0; p < subs.Count; p++)
            {
                var part = partNames.Count;
                partNames.Add((PartId(m - first, subs[p].Mask), PartName(mdl, m, subs[p].Mask), AttributesOf(mdl, subs[p].Mask)));
                foreach (var (start, end) in subs[p].Ranges)
                {
                    for (var t = Math.Max(0, start / 3); t < Math.Min(partOfTriangle.Length, (end + 2) / 3); t++)
                        partOfTriangle[t] = part;
                }
            }

            var corners = new int[triangles.Length];
            for (var i = 0; i < triangles.Length; i++)
            {
                corners[i] = -1;
                if (hidden.Length > 0 && hidden.Any(h => i >= h.Start && i < h.End))
                    continue;

                corners[i] = indices.Count;
                indices.Add(baseVertex + triangles[i]);
                if (i % 3 == 0)
                    triangleParts.Add(partOfTriangle[i / 3]);
            }

            foreach (var (name, corner, vertex) in ShapeChanges(mdl, m, 0))
            {
                if (corner >= corners.Length || corners[corner] < 0 || vertex >= mesh.VertexCount)
                    continue;

                if (!shapes.TryGetValue(name, out var list))
                    shapes[name] = list = new List<(int, int)>();
                list.Add((corners[corner], baseVertex + vertex));
                twins.TryAdd(baseVertex + vertex, baseVertex + triangles[corner]);
            }

            ReadInfluences(mdl, m, influenceStart, influenceBones, influenceWeights);
        }

        if (positions.Count == 0 || indices.Count < 3)
            return null;

        return new ViewerModelPart
        {
            Label = Path.GetFileName(gamePath),
            Group = GroupOf(gamePath),
            Slot = Path.GetFileNameWithoutExtension(gamePath).Split('_')[^1].ToLowerInvariant(),
            Positions = positions.ToArray(),
            Texture = texture.ToArray(),
            Normals = normals.ToArray(),
            Tangents = tangents.ToArray(),
            IsSkin = skin.ToArray(),
            Indices = indices.ToArray(),
            Twins = twins,
            Meshes = meshes.ToArray(),
            SameEyes = meshes.Distinct().Where(m => mdl.Meshes[m].MaterialIndex < mdl.Materials.Length
                && mdl.Materials[mdl.Meshes[m].MaterialIndex].Contains("_iri", StringComparison.OrdinalIgnoreCase) && HasSameEyes(mdl, m, meshes, positions)).ToHashSet(),
            Materials = meshes.Distinct().Where(m => mdl.Meshes[m].MaterialIndex < mdl.Materials.Length).ToDictionary(m => m, m => mdl.Materials[mdl.Meshes[m].MaterialIndex]),
            MaterialNumbers = meshes.Distinct().ToDictionary(m => m, m => (int)mdl.Meshes[m].MaterialIndex),
            TriangleParts = triangleParts.ToArray(),
            PartNames = TellTailFromEars(mdl, first, partNames).ToArray(),
            Shapes = shapes,
            BoneNames = mdl.Bones,
            InfluenceStart = influenceStart.ToArray(),
            InfluenceBones = influenceBones.ToArray(),
            InfluenceWeights = influenceWeights.ToArray()
        };
    }

    /// <summary>
    /// The corners of an eye have a mark that says which of the two eye colors it takes: red for the left one, green for the right one.
    /// Many face mods have green on both.
    /// </summary>
    private static bool HasSameEyes(MdlFile mdl, int meshIndex, List<int> meshes, List<Vector3> positions)
    {
        var (first, count) = (meshes.IndexOf(meshIndex), (int)mdl.Meshes[meshIndex].VertexCount);
        if (FindElement(mdl, meshIndex, MdlFile.VertexUsage.Color) is not { Type: MdlFile.VertexType.NByte4 } mark || !mark.Fits(mdl.RemainingData, count))
            return false;

        // How many corners of the left and of the right eye are more red than green, and the other way round.
        var (leftRed, leftGreen, rightRed, rightGreen) = (0, 0, 0, 0);
        for (var v = 0; v < count; v++)
        {
            var isRed = mdl.RemainingData[mark.At(v)] > mdl.RemainingData[mark.At(v) + 1];
            if (positions[first + v].X > 0f)
                _ = isRed ? leftRed++ : leftGreen++;
            else
                _ = isRed ? rightRed++ : rightGreen++;
        }

        return leftRed + leftGreen > 0 && rightRed + rightGreen > 0 && leftRed > leftGreen == rightRed > rightGreen;
    }

    // Weights and bone slots are stored as matching bytes: 4 per vertex in older models, 8 in newer ones.
    private static void ReadInfluences(MdlFile mdl, int meshIndex, List<int> starts, List<ushort> bones, List<float> weights, int lod = 0)
    {
        var data = mdl.RemainingData;
        var mesh = mdl.Meshes[meshIndex];
        var weightElement = FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendWeights, lod);
        var boneElement = FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendIndices, lod);
        var skinned = weightElement is { } w && boneElement is { } b
            && w.Fits(data, mesh.VertexCount) && b.Fits(data, mesh.VertexCount)
            && mesh.BoneTableIndex < mdl.BoneTables.Length;

        var table = skinned ? mdl.BoneTables[mesh.BoneTableIndex] : default;
        var slots = skinned ? Math.Min(weightElement!.Value.Size, boneElement!.Value.Size) : 0;
        for (var v = 0; v < mesh.VertexCount; v++)
        {
            var begin = weights.Count;
            var total = 0;
            for (var s = 0; s < slots; s++)
            {
                int weight = data[weightElement!.Value.At(v) + s];
                int slot = data[boneElement!.Value.At(v) + s];
                if (weight == 0 || slot >= table.BoneCount || slot >= table.BoneIndex.Length || table.BoneIndex[slot] >= mdl.Bones.Length)
                    continue;

                bones.Add(table.BoneIndex[slot]);
                weights.Add(weight);
                total += weight;
            }

            for (var i = begin; i < weights.Count; i++)
                weights[i] /= total;

            starts.Add(weights.Count);
        }
    }

    private static Vector2 ReadTexture(byte[] data, int at, MdlFile.VertexType type)
        => type switch
        {
            MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4 => new Vector2((float)BitConverter.ToHalf(data, at), (float)BitConverter.ToHalf(data, at + 2)),
            MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4
                => new Vector2(BitConverter.ToSingle(data, at), BitConverter.ToSingle(data, at + 4)),
            _ => new Vector2(float.NaN)
        };

    private readonly record struct Element(long Base, int Stride, int Offset, MdlFile.VertexType Type)
    {
        public int Size => Type switch
        {
            MdlFile.VertexType.Single3 => 12,
            MdlFile.VertexType.Single4 => 16,
            MdlFile.VertexType.Half2 => 4,
            MdlFile.VertexType.Single2 => 8,
            MdlFile.VertexType.Half4 or MdlFile.VertexType.UShort4 => 8,
            MdlFile.VertexType.UByte4 or MdlFile.VertexType.NByte4 => 4,
            _ => 0
        };

        public int At(int vertex) => (int)(Base + (long)Stride * vertex + Offset);

        public bool Fits(byte[] data, int vertexCount)
            => Size > 0 && Stride >= Offset + Size && Base >= 0 && Base + (long)Stride * vertexCount <= data.Length;
    }

    /// <summary>Where in the file one kind of data of a mesh is, such as places or weights. Null if the mesh does not have it.</summary>
    private static Element? FindElement(MdlFile mdl, int meshIndex, MdlFile.VertexUsage usage, int lod = 0)
    {
        var mesh = mdl.Meshes[meshIndex];
        foreach (var element in mdl.VertexDeclarations[meshIndex].VertexElements)
        {
            if (element.Usage != (byte)usage || element.UsageIndex != 0 || element.Stream > 2)
                continue;

            return new Element(mdl.VertexOffset[lod] + (long)mesh.VertexBufferOffset(element.Stream),
                mesh.VertexBufferStride(element.Stream), element.Offset, (MdlFile.VertexType)element.Type);
        }

        return null;
    }

    /// <summary>What a model is, by its path in the game: gear, face, hair, body and so on.</summary>
    private static string GroupOf(string gamePath)
    {
        var lower = gamePath.ToLowerInvariant();
        // Gear first: weapons are stored in folders called "/obj/body/" too.
        return lower.StartsWith("chara/equipment/") || lower.StartsWith("chara/accessory/") || lower.StartsWith("chara/weapon/") ? "Gear"
            : lower.Contains("/obj/face/") ? "Face"
            : lower.Contains("/obj/hair/") ? "Hair"
            : lower.Contains("/obj/body/") ? "Body"
            : lower.Contains("/obj/tail/") ? "Tail"
            : lower.Contains("/obj/zear/") ? "Ear"
            : "Other";
    }
}
