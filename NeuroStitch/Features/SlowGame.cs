namespace NeuroBoneEditor.Features;

/// <summary>Tells when the game has been slow for a while, so one bad moment does not make a tip blink on and off.</summary>
public sealed class SlowGame
{
    /// <summary>Slow below this many frames a second, and fine again from the other one on.</summary>
    private const double SlowBelow = 45, FineFrom = 55;

    /// <summary>How long it has to stay that way before anything changes, in ms.</summary>
    private const double Patience = 3000;

    private double _average;
    private double _since;

    public bool IsSlow { get; private set; }

    /// <param name="passed">Since the last frame, in ms.</param>
    public bool Next(double passed)
    {
        // The view was closed meanwhile, or something was loading. That says nothing about the place.
        if (passed is <= 0 or > 500)
            return IsSlow;

        _average = _average == 0 ? passed : _average + (passed - _average) * Math.Min(1, passed / 1000);
        var fps = 1000 / _average;
        _since = (IsSlow ? fps >= FineFrom : fps < SlowBelow) ? _since + passed : 0;
        if (_since < Patience)
            return IsSlow;

        _since = 0;
        return IsSlow = !IsSlow;
    }
}
