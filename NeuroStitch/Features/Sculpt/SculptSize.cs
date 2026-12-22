using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace NeuroBoneEditor.Features.Sculpt;

/// <param name="Options">What is chosen in every group, with the closest size in it.</param>
/// <param name="Names">The sizes that were changed, to tell the user.</param>
public sealed record SizePick(Dictionary<string, List<string>> Options, List<string> Names);

/// <summary>
/// Finds the size of a mod that is closest to a body, by looking at the shapes. Clothes then have to stretch less.
/// Only sizes are changed: options that bring other clothes stay as they are.
/// </summary>
public static partial class SculptSize
{
    /// <summary>The same clothes in another size have about the same number of triangles.</summary>
    private const float SameClothes = 0.05f;

    /// <summary>How much closer another size has to be, in meters, before it is taken.</summary>
    private const float Better = 0.0004f;
    private const float Far = 0.06f;
    private const int MaxModels = 60;

    /// <summary>After this long the best size so far is taken, in milliseconds.</summary>
    private const long MaxTime = 4000;

    private sealed record Look(float Distance, int Fabric);

    /// <param name="load">Loads models the way they lie on the character.</param>
    /// <returns>Null if no other size is closer.</returns>
    public static SizePick? Closest(ModModels mod, IReadOnlyDictionary<string, List<string>> options, SculptMesh body, bool sculpted, Func<List<ModModels.Model>, List<SculptPiece>> load)
    {
        var sizes = mod.Groups.Where(g => IsSizeGroup(g.Name, g.Options, g.OnlyOne)).ToList();
        if (sizes.Count == 0)
            return null;

        var clock = Stopwatch.StartNew();
        var measure = new Measure(body, sculpted);
        var seen = new Dictionary<(string, string, ushort?), Look?>();
        var chosen = options.ToDictionary(o => o.Key, o => o.Value.ToList());
        var names = new Dictionary<string, string>();

        // A second time around, as one group often only counts after another one was changed, such as the body and then its size.
        for (var round = 0; round < 2; round++)
        {
            var changed = false;
            foreach (var group in sizes)
            {
                if (Of(chosen) is not { } now)
                    continue;

                var bent = chosen.GetValueOrDefault(group.Name)?.Any(o => mod.IsRetargeted(group.Name, o)) == true;
                var (best, bestCost) = ((string?)null, bent ? float.MaxValue : Cost(now) - Better);
                foreach (var option in group.Options.Where(o => chosen.GetValueOrDefault(group.Name)?.Contains(o) != true && !mod.IsRetargeted(group.Name, o)))
                {
                    if (clock.ElapsedMilliseconds > MaxTime)
                        break;

                    var other = new Dictionary<string, List<string>>(chosen) { [group.Name] = [option] };
                    if (Of(other) is { } look && SameKind(now, look) && Cost(look) is var cost && cost < bestCost)
                        (best, bestCost) = (option, cost);
                }

                if (best == null)
                    continue;

                chosen[group.Name] = [best];
                names[group.Name] = best;
                changed = true;
            }

            if (!changed)
                break;
        }

        return names.Count == 0 ? null : new SizePick(chosen, names.Values.ToList());

        Dictionary<string, Look>? Of(Dictionary<string, List<string>> choice)
        {
            var found = new Dictionary<string, Look>();
            foreach (var versions in mod.Find(choice).GroupBy(m => ModModels.KeyOf(m.GamePath)).Where(g => g.Key.Split('_')[^1] is "top" or "dwn"))
            {
                var first = versions.First();
                var key = (first.GamePath, first.File, first.Attributes);
                if (!seen.TryGetValue(key, out var look))
                {
                    if (seen.Count >= MaxModels)
                        return null;

                    seen[key] = look = load(versions.ToList()).FirstOrDefault() is { } piece ? measure.Of(piece) : null;
                }

                if (look == null)
                    return null;
                found[versions.Key] = look;
            }

            return found.Count == 0 ? null : found;
        }
    }

    private static float Cost(Dictionary<string, Look> looks)
        => looks.Values.Average(l => l.Distance);

    private static bool SameKind(Dictionary<string, Look> a, Dictionary<string, Look> b)
        => a.Count == b.Count && a.All(l => b.TryGetValue(l.Key, out var other) && MathF.Abs(other.Fabric - l.Value.Fabric) <= SameClothes * MathF.Max(other.Fabric, l.Value.Fabric));

    private sealed class Measure
    {
        private const float SameTexture = 0.01f;
        private const float FarSkin = 0.15f;

        private readonly Vector3[] _places;
        private readonly Vector3[] _ways;
        private readonly PointTree _tree;

        // The skin by its place on the texture, to find the same spot on another body.
        private readonly Vector3[] _skin;
        private readonly PointTree _texture;

        public Measure(SculptMesh body, bool sculpted)
        {
            var (places, ways) = sculpted ? (body.Current, body.Normals) : (body.Base, body.BaseNormals);
            var spots = body.Parts.Where(p => p.Group == SculptGroup.Body).SelectMany(p => p.Indices).Distinct().ToArray();
            _places = spots.Select(s => places[s]).ToArray();
            _ways = spots.Select(s => ways[s]).ToArray();
            _tree = new PointTree(_places);

            var skin = new List<(Vector3 Texture, Vector3 Place)>();
            for (var m = 0; m < body.Models.Count; m++)
            {
                var (model, joined) = (body.Models[m], body.Joined[m]);
                if (SculptMesh.GroupOf(model.Group) != SculptGroup.Body || model.Texture.Length != joined.Length)
                    continue;

                for (var v = 0; v < joined.Length; v++)
                {
                    if (model.IsSkin[v] && OnTexture(model.Texture[v]) is { } place)
                        skin.Add((place, places[joined[v]]));
                }
            }

            _skin = skin.Select(s => s.Place).ToArray();
            _texture = new PointTree(skin.Select(s => s.Texture).ToArray());
        }

        /// <summary>The texture repeats, so only the part after the comma counts.</summary>
        private static Vector3? OnTexture(Vector2 texture)
            => float.IsFinite(texture.X + texture.Y) ? new Vector3(texture.X - MathF.Floor(texture.X), texture.Y - MathF.Floor(texture.Y), 0f) : null;

        /// <summary>How far the skin in the model is from the same skin on this body, and how deep the fabric lies in it.</summary>
        public Look Of(SculptPiece piece)
        {
            var shape = piece.Shape;
            var (skin, skins, deep, fabrics) = (0f, 0, 0f, 0);
            Span<int> near = stackalloc int[1];
            Span<float> square = stackalloc float[1];
            for (var s = 0; s < shape.Base.Length; s += 2)
            {
                var off = Far;
                if (_tree.Nearest(shape.Base[s], Far, near, square) > 0)
                    off = Vector3.Dot(shape.Base[s] - _places[near[0]], _ways[near[0]]);
                if (piece.Skin[s])
                {
                    skin += MathF.Abs(off);
                    skins++;
                }
                else if (off < Far)
                {
                    deep += MathF.Max(0f, -off);
                    fabrics++;
                }
            }

            var (same, sames, all) = (0f, 0, 0);
            for (var m = 0; m < shape.Models.Count && _skin.Length > 0; m++)
            {
                var (model, joined) = (shape.Models[m], shape.Joined[m]);
                if (model.Texture.Length != joined.Length)
                    continue;

                for (var v = 0; v < joined.Length; v += 3)
                {
                    if (!model.IsSkin[v] || OnTexture(model.Texture[v]) is not { } place)
                        continue;

                    all++;
                    if (_texture.Nearest(place, SameTexture, near, square) > 0 && Vector3.Distance(_skin[near[0]], shape.Base[joined[v]]) is var distance and < FarSkin)
                    {
                        same += distance;
                        sames++;
                    }
                }
            }

            var fabric = 0;
            for (var i = 0; i + 2 < piece.Shown.Length; i += 3)
                fabric += piece.Part.IsSkin[piece.Shown[i]] ? 0 : 1;

            // Without the same skin, the nearest skin has to do. That is always closer, so it counts double.
            var inside = deep / Math.Max(1, fabrics);
            var apart = sames >= 60 && sames > all / 2 ? same / sames : float.MaxValue;
            var nearest = skins >= 100 ? skin / skins : inside;

            // Much further than the nearest skin: the textures have another layout, so it was not the same skin after all.
            if (apart > nearest * 5f + 0.015f)
                apart = 2f * nearest;
            return new Look(apart + inside, fabric);
        }
    }

    [GeneratedRegex(@"\b(x*s|m|x*l|[a-k]{1,2}[ -]?cups?|small|medium|large|big|huge|size|sizes|body|bodies|chest|breasts?|bust|boobs?|legs?|hips?|thighs?|butt|buff|perky|natural|rue\w*|bibo|yab|yas|lava\w*|neo\w*|uranus|urs|rs|eve|gen3|tbse|hrbody|yiggle|watermelon|teardrop|masc|flat|pecs|cute|firm|bimbo|yet another)\b|rue|bibo|neolithe|lavabod", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    /// <summary>Whether a group of a mod picks the body size, such as Rue, YAB or Lavabod.</summary>
    public static bool IsSizeGroup(string name, string[] options, bool onlyOne)
        => onlyOne && options.Length > 1 && name != ModOptionWriter.GroupName && options.Append(name).Any(n => SizeRegex().IsMatch(n));
}
