namespace NeuroBoneEditor.Features;

/// <summary>
/// Tells a 3D view when the models of the character have to be loaded again. The first time that is at once. After a change it waits a moment,
/// as a character that just appeared or got other mods is not complete right away.
/// </summary>
public sealed class ModelWatch
{
    private const int LookEvery = 250;
    private const int Settle = 600;
    private const int RetryAfter = 3000;

    private int _seen;
    private int _loaded;
    private long _since;
    private long _nextLook;
    private long _nextTry;

    /// <param name="look">A number that changes with the models, such as <see cref="BoneSkeletonReader.ModelsKey"/>. 0 while there is no character.</param>
    public bool ShouldLoad(Func<int> look)
    {
        var now = Environment.TickCount64;
        if (now >= _nextLook)
        {
            _nextLook = now + LookEvery;
            if (look() is var seen && seen != _seen)
                (_seen, _since) = (seen, now);
        }

        return _seen != 0 && _seen != _loaded && now >= _nextTry && (_loaded == 0 || now - _since >= Settle);
    }

    /// <summary>The models as they were seen last are being loaded.</summary>
    public void Started()
        => _loaded = _seen;

    /// <summary>It did not work, so try again in a few seconds.</summary>
    public void Failed()
        => (_loaded, _nextTry) = (0, Environment.TickCount64 + RetryAfter);

    /// <summary>Load again now, also when nothing changed.</summary>
    public void Reset()
        => (_loaded, _nextLook, _nextTry) = (0, 0, 0);
}
