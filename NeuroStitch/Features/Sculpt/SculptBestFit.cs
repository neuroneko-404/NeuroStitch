using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>
/// Fits clothes, looks at the result like a person would, and tries again a little differently when skin shows that should not.
/// The best try is kept. Most clothes are good the first time and cost nothing extra.
/// </summary>
public static class SculptBestFit
{
    /// <summary>Less extra skin than this can hardly be seen, in percent.</summary>
    private const float Good = 0.3f;

    /// <summary>With more extra skin than this, letting everything rise together is tried as well, in percent.</summary>
    private const float Little = 0.03f;

    /// <summary>With more extra skin than this, evening out pressed the fabric into the body. Lying a bit higher does not help then, in percent.</summary>
    private const float Pressed = 1f;

    /// <summary>How much further from the skin each try lies, in meters.</summary>
    private static readonly float[] Higher = [0.0005f, 0.001f, 0.002f, 0.003f];

    /// <summary>No new try is started after this long, in milliseconds.</summary>
    private const long MaxTime = 3000;

    /// <param name="body">The body it is fitted to, the same as in <paramref name="fit"/>.</param>
    public static SculptFitResult Fit(SculptFit fit, SculptPiece piece, SculptMesh body, bool sculpted, float gap, float snug, float original, bool fresh)
    {
        var skin = sculpted ? body.Current.ToArray() : body.Base;
        var below = SculptCheck.Below(piece, body);
        var clock = Stopwatch.StartNew();
        var first = fit.Fit(piece, gap, snug, original, fresh);
        if (SculptRing.IsRing(piece) || Look(first) is not { } start || start.ExtraSkin <= Little)
            return first;

        var together = false;
        var other = fit.Fit(piece, gap, snug, original, fresh, true);
        if (Look(other) is { } second && Cost(second, 0f) < Cost(start, 0f))
            (first, start, together) = (other, second, true);
        if (start.ExtraSkin <= Good)
            return first;

        var (best, bestCost, bestGap) = (first, Cost(start, 0f), gap);
        bool Try(float more, float look, bool always = false)
        {
            if (!always && clock.ElapsedMilliseconds > MaxTime)
                return true;

            var result = fit.Fit(piece, gap + more, snug, look, fresh, together);
            if (Look(result) is not { } check)
                return false;

            if (Cost(check, more) is var cost && cost < bestCost)
                (best, bestCost, bestGap) = (result, cost, gap + more);
            return check.ExtraSkin <= Good;
        }

        var bestLook = original;
        if (start.ExtraSkin > Pressed)
        {
            // Very big curves: keep a little less of the original look, so the fabric can go all the way around them.
            foreach (var look in new[] { 0.75f, 0.5f }.Select(l => l * original).Where(l => l < original - 0.1f))
            {
                var before = bestCost;
                // This helps a lot, so it is not skipped on a busy computer.
                if (Try(0f, look, true))
                    return best;
                if (bestCost < before)
                    bestLook = look;
            }
        }

        foreach (var more in Higher)
        {
            if (Try(more, bestLook))
                return best;
        }

        // Following the body more closely can help where a fold of the fabric cuts into the skin.
        foreach (var look in new[] { 0.5f, 0f }.Where(l => l < original - 0.1f))
        {
            if (Try(bestGap - gap, original * look))
                return best;
        }

        return best;

        SculptCheck? Look(SculptFitResult result)
            => SculptCheck.Of(piece, piece.Part.Positions.Select((p, v) => p + result.Offsets[piece.Spots[v]]).ToArray(), skin, below,
                piece.Shape.Base.Select((p, v) => p + result.Offsets[v]).ToArray());
    }

    /// <summary>Skin that shows is worst. Lying further off and stretching count a little, so they are only taken when they help.</summary>
    private static float Cost(SculptCheck check, float more)
        => check.ExtraSkin + check.Stretch * 0.05f + more * 100f;
}
