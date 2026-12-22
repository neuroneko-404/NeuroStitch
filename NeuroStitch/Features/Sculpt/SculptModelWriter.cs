using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace NeuroBoneEditor.Features;

public static partial class ModelMeshLoader
{
    /// <summary>
    /// A copy of a model file with a sculpt put on it. Only the places and directions of the skin change, and the bones if asked for;
    /// everything else in the file stays the same.
    /// </summary>
    /// <param name="shape">The shape given to just this model, before anything else.</param>
    /// <param name="bones">If given, the model hangs on the same bones as this body.</param>
    /// <param name="deformers">The steps that fit this model to the character's race, or null if it was made for that race.</param>
    /// <param name="clothes">Clothes can be turned any way, so their fabric follows the closest skin. Skin only follows skin that faces the same way.</param>
    /// <param name="place">Where the whole model is moved to, after the sculpt.</param>
    /// <returns>Null if the sculpt does not touch this model.</returns>
    public static byte[]? Reshape(byte[] original, Sculpt.SculptField? field, List<RacialDeformer>? deformers, IReadOnlyDictionary<string, string> boneParents, bool clothes,
        Sculpt.SculptPlace? place = null, Sculpt.SculptField? shape = null, Sculpt.SculptFit? bones = null)
        => Reshape(original, field, deformers, boneParents, clothes, place, shape, bones, null);

    private static byte[]? Reshape(byte[] original, Sculpt.SculptField? field, List<RacialDeformer>? deformers, IReadOnlyDictionary<string, string> boneParents, bool clothes,
        Sculpt.SculptPlace? place = null, Sculpt.SculptField? shape = null, Sculpt.SculptFit? bones = null, OtherRace? onto = null)
    {
        var mdl = new MdlFile(original);
        if (!mdl.Valid)
            return null;

        var bytes = (byte[])original.Clone();
        var start = bytes.Length - mdl.RemainingData.Length;
        var touched = 0;
        var rig = bones == null ? null : new Rig(mdl, bones, boneParents);
        var lods = Math.Min((int)mdl.LodCount, mdl.Lods.Length);
        for (var lod = 0; lod < lods; lod++)
        {
            var info = mdl.Lods[lod];
            var meshes = Enumerable.Range(info.MeshIndex, info.MeshCount)
                .Concat(Enumerable.Range(info.ShadowMeshIndex, info.ShadowMeshCount))
                .Where(m => m < mdl.Meshes.Length && m < mdl.VertexDeclarations.Length).Distinct();
            foreach (var m in meshes)
                touched += ReshapeMesh(mdl, m, lod, bytes, start, field, deformers, boneParents, clothes, place, shape, rig, onto);
        }

        return touched == 0 ? null : rig?.Finish(bytes, start) ?? bytes;
    }

    /// <summary>The same model made for another race, so it looks the same on this character. For putting it together with a model of that race.</summary>
    /// <param name="from">The steps that fit the race it was made for to the character's race, or null if that is the same.</param>
    /// <param name="to">The same for the race it has to be made for.</param>
    public static byte[] ToRace(byte[] original, List<RacialDeformer>? from, List<RacialDeformer>? to, IReadOnlyDictionary<string, string> boneParents)
        => Reshape(original, null, from, boneParents, true, onto: new OtherRace(to)) ?? original;

    /// <summary>
    /// Makes a model of any race fit another one. The game only knows the way from a basic race to those that borrow from it,
    /// so between two others, such as Au Ra and Miqo'te, it goes over the race both borrow from.
    /// </summary>
    /// <returns>Null if there is no way.</returns>
    public static byte[]? BetweenRaces(byte[] original, PbdFile pbd, ushort from, ushort to, IReadOnlyDictionary<string, string> boneParents)
    {
        if (from == to)
            return original;

        foreach (var shared in ((GenderRace)from).Dependencies().Intersect(((GenderRace)to).Dependencies()).Select(r => (ushort)r))
        {
            if (GetDeformers(pbd, from, shared) is not { } back || GetDeformers(pbd, to, shared) is not { } there)
                continue;

            var basic = back.Count == 0 ? original : ToRace(original, null, back, boneParents);
            return there.Count == 0 ? basic : ToRace(basic, there, null, boneParents);
        }

        return null;
    }

    private sealed record OtherRace(List<RacialDeformer>? Steps);

    /// <summary>The bones of a model, with room for more. Vertices point into a list of at most 64 bones for each mesh.</summary>
    private sealed class Rig(MdlFile mdl, Sculpt.SculptFit body, IReadOnlyDictionary<string, string> boneParents)
    {
        private const int MaxSlots = 64;

        private readonly List<string> _bones = mdl.Bones.ToList();
        private readonly List<ushort>[] _tables = mdl.BoneTables.Select(t => t.BoneIndex.Take((int)t.BoneCount).ToList()).ToArray();

        public readonly Sculpt.SculptFit Body = body;

        /// <summary>The place of a bone in the list of a mesh, or of the closest bone above it if the list is full. -1 if there is none.</summary>
        private int Slot(int table, string bone)
        {
            for (var depth = 0; depth < 64; depth++)
            {
                var index = _bones.IndexOf(bone);
                var slot = index < 0 ? -1 : _tables[table].IndexOf((ushort)index);
                if (slot >= 0)
                    return slot;

                if (_tables[table].Count < MaxSlots)
                {
                    if (index < 0)
                    {
                        index = _bones.Count;
                        _bones.Add(bone);
                    }

                    _tables[table].Add((ushort)index);
                    return _tables[table].Count - 1;
                }

                if (!boneParents.TryGetValue(bone, out var parent) || parent == bone)
                    break;

                bone = parent;
            }

            return -1;
        }

        /// <summary>Writes the new weights of one mesh and returns them as they ended up in the file.</summary>
        public (string Bone, float Weight)[]?[] Write(byte[] bytes, int start, int table, Dictionary<string, float>?[] wanted, Element weightElement, Element boneElement)
        {
            var written = new (string, float)[]?[wanted.Length];
            var slots = Math.Min(weightElement.Size, boneElement.Size);

            // The most important bones first, in case there is no room for all of them.
            var found = new Dictionary<string, int>();
            foreach (var bone in wanted.Where(w => w != null).SelectMany(w => w!).GroupBy(w => w.Key).OrderByDescending(g => g.Sum(w => w.Value)).Select(g => g.Key))
                found[bone] = Slot(table, bone);

            for (var v = 0; v < wanted.Length; v++)
            {
                if (wanted[v] is not { } weights)
                    continue;

                var used = weights.Where(w => found[w.Key] >= 0).GroupBy(w => found[w.Key]).Select(g => (Slot: g.Key, Weight: g.Sum(w => w.Value)))
                    .OrderByDescending(w => w.Weight).Take(slots).Where(w => w.Weight > 0.002f).ToArray();
                var total = used.Sum(w => w.Weight);
                if (total <= 0f)
                    continue;

                // Together they have to be exactly 255.
                var parts = used.Select(w => (int)MathF.Round(w.Weight / total * 255f)).ToArray();
                parts[0] += 255 - parts.Sum();
                for (var s = 0; s < slots; s++)
                {
                    bytes[start + weightElement.At(v) + s] = s < parts.Length ? (byte)parts[s] : (byte)0;
                    bytes[start + boneElement.At(v) + s] = s < parts.Length ? (byte)used[s].Slot : (byte)0;
                }

                written[v] = used.Select((w, i) => (_bones[_tables[table][w.Slot]], parts[i] / 255f)).ToArray();
            }

            return written;
        }

        /// <summary>Puts the longer lists into the file. Null if there are no new bones, so the file can stay as it is.</summary>
        public byte[]? Finish(byte[] bytes, int start)
        {
            if (_tables.Select((t, i) => t.Count == mdl.BoneTables[i].BoneCount).All(same => same))
                return null;

            for (var i = 0; i < _tables.Length; i++)
            {
                var old = mdl.BoneTables[i];
                var list = _tables[i].ToArray();
                old.BoneCount = (uint)list.Length;

                // Older files always have room for all 64.
                if (mdl.Version == MdlFile.V5)
                    Array.Resize(ref list, MaxSlots);
                old.BoneIndex = list;
                mdl.BoneTables[i] = old;
            }

            var boxes = mdl.BoneBoundingBoxes.ToList();
            while (boxes.Count < _bones.Count)
                boxes.Add(boxes.Count > 0 ? boxes[0] : mdl.ModelBoundingBoxes);
            mdl.Bones = _bones.ToArray();
            mdl.BoneBoundingBoxes = boxes.ToArray();
            mdl.RemainingData = bytes[start..];
            return mdl.Write();
        }
    }

    private static int ReshapeMesh(MdlFile mdl, int meshIndex, int lod, byte[] bytes, int start, Sculpt.SculptField? field,
        List<RacialDeformer>? deformers, IReadOnlyDictionary<string, string> boneParents, bool clothes, Sculpt.SculptPlace? place,
        Sculpt.SculptField? shape, Rig? rig, OtherRace? onto)
    {
        var mesh = mdl.Meshes[meshIndex];
        var data = mdl.RemainingData;
        int count = mesh.VertexCount;
        if (count == 0 || FindElement(mdl, meshIndex, MdlFile.VertexUsage.Position, lod) is not { } position
            || position.Type is not (MdlFile.VertexType.Half4 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4)
            || !position.Fits(data, count))
            return 0;

        var places = new Vector3[count];
        for (var v = 0; v < count; v++)
            places[v] = ReadDirection(data, position.At(v), position.Type);

        // The sculpt is made on the model as fitted to the character's race, while the file has to stay as it was before fitting.
        // Fitting is the same small matrix for a whole spot, so trying three directions is enough to undo it.
        var fitted = places;
        var start0 = places;
        Vector3[]? fitX = null, fitY = null, fitZ = null;
        var (starts, bones, weights) = (new List<int> { 0 }, new List<ushort>(), new List<float>());
        if (deformers != null || rig != null || onto != null)
            ReadInfluences(mdl, meshIndex, starts, bones, weights, lod);
        var rigged = mdl.Bones;

        Vector3[] Fit(Vector3 shift, List<RacialDeformer> steps)
        {
            var part = new ViewerModelPart
            {
                Positions = places.Select(p => p + shift).ToArray(), BoneNames = rigged,
                InfluenceStart = starts.ToArray(), InfluenceBones = bones.ToArray(), InfluenceWeights = weights.ToArray()
            };
            Refit(part, steps, boneParents);
            return part.Positions;
        }

        if (deformers != null)
            start0 = fitted = Fit(Vector3.Zero, deformers);

        var ownSkin = mesh.MaterialIndex < mdl.Materials.Length && SkinRegex().IsMatch(mdl.Materials[mesh.MaterialIndex]);
        var rerigged = new bool[count];
        if (rig != null && mesh.BoneTableIndex < mdl.BoneTables.Length
            && FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendWeights, lod) is { } weightElement && weightElement.Fits(data, count)
            && FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendIndices, lod) is { } boneElement && boneElement.Fits(data, count))
        {
            var wanted = new Dictionary<string, float>?[count];
            Parallel.For(0, count, v =>
            {
                var own = Enumerable.Range(starts[v], starts[v + 1] - starts[v]).Select(i => (rigged[bones[i]], weights[i])).ToArray();
                wanted[v] = rig.Body.MatchBones(shape?.Find(fitted[v], null, out var move, out _, ownSkin) == true ? fitted[v] + move : fitted[v], own);
            });

            // The game fits the model to the race by its bones, so from here on the new ones count.
            var written = rig.Write(bytes, start, mesh.BoneTableIndex, wanted, weightElement, boneElement);
            if (written.Any(w => w != null))
            {
                var (newStarts, newBones, newWeights, names) = (new List<int> { 0 }, new List<ushort>(), new List<float>(), rigged.ToList());
                for (var v = 0; v < count; v++)
                {
                    rerigged[v] = written[v] != null;
                    var now = written[v] ?? Enumerable.Range(starts[v], starts[v + 1] - starts[v]).Select(i => (rigged[bones[i]], weights[i])).ToArray();
                    foreach (var (bone, weight) in now)
                    {
                        var index = names.IndexOf(bone);
                        if (index < 0)
                        {
                            index = names.Count;
                            names.Add(bone);
                        }

                        newBones.Add((ushort)index);
                        newWeights.Add(weight);
                    }

                    newStarts.Add(newBones.Count);
                }

                (starts, bones, weights, rigged) = (newStarts, newBones, newWeights, names.ToArray());
                if (deformers != null)
                    start0 = Fit(Vector3.Zero, deformers);
            }
        }

        // For a file of another race: the way back is that of the other race.
        var back0 = onto != null ? onto.Steps : deformers;
        if (onto != null)
            start0 = back0 == null ? places : Fit(Vector3.Zero, back0);
        if (back0 != null)
            (fitX, fitY, fitZ) = (Fit(Vector3.UnitX, back0), Fit(Vector3.UnitY, back0), Fit(Vector3.UnitZ, back0));

        var directions = new[] { MdlFile.VertexUsage.Normal, MdlFile.VertexUsage.Tangent1, MdlFile.VertexUsage.Tangent2 }
            .Select(usage => FindElement(mdl, meshIndex, usage, lod)).Where(e => e is { } found && found.Fits(data, count)).Select(e => e!.Value).ToArray();
        var normals = FindElement(mdl, meshIndex, MdlFile.VertexUsage.Normal, lod) is { } n && n.Fits(data, count) ? n : (Element?)null;
        var skin = !clothes || mesh.MaterialIndex < mdl.Materials.Length && SkinRegex().IsMatch(mdl.Materials[mesh.MaterialIndex]);

        // Skin that comes with fitted clothes becomes the skin of the body itself. The hands in gloves are not: those stay as they were made.
        var sameTexture = false;
        var bodySkin = ownSkin && rig != null && shape != null && !IsSkinCard(mdl.Materials[mesh.MaterialIndex]) ? OnBody(rig.Body.Skin, out sameTexture) : null;
        var uv = FindElement(mdl, meshIndex, MdlFile.VertexUsage.UV, lod) is { } u && u.Fits(data, count) ? u : (Element?)null;
        var tangents = FindElement(mdl, meshIndex, MdlFile.VertexUsage.Tangent1, lod) is { Type: MdlFile.VertexType.NByte4 } t1 && t1.Fits(data, count) ? t1 : (Element?)null;

        Sculpt.BodySkin.Spot?[]? OnBody(Sculpt.BodySkin body, out bool same)
        {
            same = false;
            if (FindElement(mdl, meshIndex, MdlFile.VertexUsage.UV, lod) is not { } at || !at.Fits(data, count))
                return null;

            var hand = new bool[count];
            for (var v = 0; v < count; v++)
                hand[v] = Enumerable.Range(starts[v], starts[v + 1] - starts[v]).Any(i => weights[i] > 0.02f && (Sculpt.LimbShare.Of(rigged[bones[i]]) & 8) != 0);
            var on = Enumerable.Range(0, count).Where(v => !hand[v]).ToArray();
            var there = on.Select(v => shape!.Find(fitted[v], null, out var move, out _, true) ? fitted[v] + move : fitted[v]).ToArray();
            if (body.Match(there, on.Select(v => ReadTexture(data, at.At(v), at.Type)).ToArray(), out same) is not { } spots)
                return null;

            var all = new Sculpt.BodySkin.Spot?[count];
            for (var i = 0; i < on.Length; i++)
                all[on[i]] = spots[i];
            return all;
        }

        var touched = 0;
        Parallel.For(0, count, v =>
        {
            Vector3? facing = null;
            if (skin && normals is { } normal && ReadDirection(data, normal.At(v), normal.Type) is var stored && stored.LengthSquared() > 0.25f)
                facing = stored;

            // The shape of the model itself comes first, as that puts it onto the body the sculpt was made for.
            var (offset, turn) = (Vector3.Zero, Vector3.Zero);
            var changed = shape?.Find(fitted[v], null, out offset, out turn, ownSkin) == true;
            var body = bodySkin?[v];
            if (body is { } spot)
                (offset, turn, changed) = (spot.Place - fitted[v], Vector3.Zero, true);
            if (field != null && field.Find(fitted[v] + offset, facing, out var skinOffset, out var skinTurn))
            {
                changed = true;
                offset += skinOffset;
                turn += skinTurn;
            }

            if (rerigged[v])
                Interlocked.Increment(ref touched);
            if (!changed && place == null && !rerigged[v] && onto == null)
                return;

            if (place != null)
                offset = place.Apply(fitted[v] + offset) - fitted[v];

            // From where the game will put it now.
            offset += fitted[v] - start0[v];

            if (fitX != null)
            {
                var (x, y, z) = (fitX[v] - start0[v], fitY![v] - start0[v], fitZ![v] - start0[v]);
                var fit = new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
                if (Matrix4x4.Invert(fit, out var back))
                    offset = Vector3.TransformNormal(offset, back);
            }

            var moved = places[v] + offset;
            if (!float.IsFinite(moved.LengthSquared()))
                return;

            WriteDirection(bytes, start + position.At(v), position.Type, moved);
            if (body is { } exact)
            {
                // Directions are read from here below, so a sculpt still turns them.
                if (normals is { } facingAt)
                    WriteDirection(bytes, start + facingAt.At(v), facingAt.Type, exact.Normal);
                if (sameTexture && uv is { } textureAt)
                    WriteTexture(bytes, start + textureAt.At(v), textureAt.Type, exact.Texture);
                if (sameTexture && tangents is { } alongAt && exact.Tangent.AsVector3().LengthSquared() > 0.5f)
                {
                    WriteDirection(bytes, start + alongAt.At(v), alongAt.Type, exact.Tangent.AsVector3());
                    bytes[start + alongAt.At(v) + 3] = (byte)(exact.Tangent.W < 0f ? 0 : 255);
                }
            }

            var angle = turn.Length();
            if (angle > 1e-4f || place != null)
            {
                var rotation = angle > 1e-4f ? Quaternion.CreateFromAxisAngle(turn / angle, angle) : Quaternion.Identity;
                foreach (var element in directions)
                {
                    var direction = ReadDirection(bytes, start + element.At(v), element.Type);
                    var length = direction.Length();

                    // Some models leave these empty or use them for something else.
                    if (length is not (> 0.7f and < 1.3f))
                        continue;

                    direction = Vector3.Transform(direction, rotation);
                    if (place != null)
                        direction = place.Point(direction, normals is { } own && element.At(v) == own.At(v));
                    WriteDirection(bytes, start + element.At(v), element.Type, direction);
                }
            }

            Interlocked.Increment(ref touched);
        });
        return touched;
    }

    /// <summary>The same for every copy of a model, also if it was given other materials.</summary>
    public static string ContentHash(byte[] bytes)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new MdlFile(bytes).RemainingData).AsSpan(0, 8));

    private static Vector3 ReadDirection(byte[] data, int at, MdlFile.VertexType type)
        => type switch
        {
            MdlFile.VertexType.Half4 => new Vector3((float)BitConverter.ToHalf(data, at), (float)BitConverter.ToHalf(data, at + 2), (float)BitConverter.ToHalf(data, at + 4)),
            MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4 => new Vector3(BitConverter.ToSingle(data, at), BitConverter.ToSingle(data, at + 4), BitConverter.ToSingle(data, at + 8)),
            MdlFile.VertexType.NByte4 => new Vector3(data[at], data[at + 1], data[at + 2]) * (2f / 255f) - Vector3.One,
            _ => Vector3.Zero
        };

    private static void WriteTexture(byte[] data, int at, MdlFile.VertexType type, Vector2 value)
    {
        for (var i = 0; i < 2; i++)
        {
            if (type is MdlFile.VertexType.Half2 or MdlFile.VertexType.Half4)
                BitConverter.TryWriteBytes(data.AsSpan(at + 2 * i), (Half)value[i]);
            else if (type is MdlFile.VertexType.Single2 or MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4)
                BitConverter.TryWriteBytes(data.AsSpan(at + 4 * i), value[i]);
        }
    }

    // Writes only the first three numbers. The fourth means something else and is left alone.
    private static void WriteDirection(byte[] data, int at, MdlFile.VertexType type, Vector3 value)
    {
        for (var i = 0; i < 3; i++)
        {
            switch (type)
            {
                case MdlFile.VertexType.Half4:
                    BitConverter.TryWriteBytes(data.AsSpan(at + 2 * i), (Half)value[i]);
                    break;
                case MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4:
                    BitConverter.TryWriteBytes(data.AsSpan(at + 4 * i), value[i]);
                    break;
                case MdlFile.VertexType.NByte4:
                    data[at + i] = (byte)Math.Clamp(MathF.Round((value[i] + 1f) * 127.5f), 0f, 255f);
                    break;
            }
        }
    }

    /// <summary>The chosen models of a mod, fitted to the character. One for each piece, in the version that is closest to the character's race.</summary>
    /// <param name="shapes">The shapes saved for this item.</param>
    public static List<Sculpt.SculptPiece> LoadItem(Sculpt.SculptItem item, IReadOnlyDictionary<string, string> shapes, IEnumerable<Sculpt.ModModels.Model> models, PbdFile? pbd, ushort race,
        IReadOnlyDictionary<string, string> boneParents, Func<Sculpt.ModModels.Model, byte[]?> read, List<string> problems, Func<List<Sculpt.ModModels.Model>>? others = null)
    {
        var pieces = new List<Sculpt.SculptPiece>();
        foreach (var versions in models.GroupBy(m => Sculpt.ModModels.KeyOf(m.GamePath)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var (model, steps) = versions.Select(m => (Model: m, Steps: ModelRace(m.GamePath) == race || pbd == null ? [] : GetDeformers(pbd, race, ModelRace(m.GamePath))))
                .OrderBy(m => ModelRace(m.Model.GamePath) == race ? -1 : m.Steps?.Count ?? int.MaxValue).First();
            try
            {
                if (read(model) is not { Length: > 0 } bytes)
                {
                    problems.Add($"{versions.Key} could not be read");
                    continue;
                }

                // Tails and ears of any race are shown the way NeuroStitch makes them for yours.
                var content = ContentHash(bytes);
                if (steps == null && pbd != null && versions.Key.Split('_')[^1] is "til" or "zer" && BetweenRaces(bytes, pbd, ModelRace(model.GamePath), race, boneParents) is { } changed)
                    (bytes, steps) = (changed, []);
                if (ReadModel(bytes, model.GamePath, false, true, model.Attributes, shown: ShownNow(model.File)) is not { } part)
                {
                    problems.Add($"{versions.Key} is empty with these options");
                    continue;
                }

                var skin = part.IsSkin.All(s => s) ? null : ReadModel(bytes, model.GamePath, true, false, null, true);
                if (steps == null)
                    problems.Add($"{versions.Key} is not made for your race");
                else if (steps.Count > 0)
                {
                    Refit(part, steps, boneParents);
                    if (skin != null)
                        Refit(skin, steps, boneParents);
                }

                pieces.Add(new Sculpt.SculptPiece(item, versions.Key, part, skin, model, content, shapes.GetValueOrDefault(Sculpt.SculptItem.ShapeKey(versions.Key, content), string.Empty)));
            }
            catch (Exception ex)
            {
                problems.Add($"{versions.Key}: {ex.GetType().Name}");
            }
        }

        foreach (var piece in pieces.Where(p => others != null && p.NeedsSkin && p.CanFit))
            piece.MadeFor = FindSkin(piece, others!(), pbd, race, boneParents, read);
        return pieces;
    }

    /// <summary>Looks for another model in the mod that has the same fabric, together with the skin below it.</summary>
    public static ViewerModelPart? FindSkin(Sculpt.SculptPiece piece, List<Sculpt.ModModels.Model> others, PbdFile? pbd, ushort race, IReadOnlyDictionary<string, string> boneParents,
        Func<Sculpt.ModModels.Model, byte[]?> read)
    {
        var (found, best) = ((ViewerModelPart?)null, 0.5f);
        // Made once, outside the loop: stackalloc in a loop keeps taking stack until the method ends.
        Span<int> near = stackalloc int[1];
        Span<float> square = stackalloc float[1];
        foreach (var other in others)
        {
            try
            {
                var steps = ModelRace(other.GamePath) == race || pbd == null ? [] : GetDeformers(pbd, race, ModelRace(other.GamePath));
                if (steps == null || read(other) is not { Length: > 0 } bytes || ReadModel(bytes, other.GamePath, false, true) is not { } fabric
                    || fabric.IsSkin.All(s => s) || ReadModel(bytes, other.GamePath, true, false, null, true) is not { } skin)
                    continue;

                if (steps.Count > 0)
                {
                    Refit(fabric, steps, boneParents);
                    Refit(skin, steps, boneParents);
                }

                var tree = new Sculpt.PointTree(fabric.Positions);
                var (same, all) = (0, 0);
                for (var v = 0; v < piece.Part.Positions.Length; v += 7)
                {
                    all++;
                    same += tree.Nearest(piece.Part.Positions[v], 0.0005f, near, square);
                }

                if (same > best * all)
                    (found, best) = (skin, (float)same / all);
            }
            catch (Exception)
            {
                // It only helps the fit, which works without it too.
            }
        }

        if (found != null)
            found.Group = "Body";
        return found;
    }
}
