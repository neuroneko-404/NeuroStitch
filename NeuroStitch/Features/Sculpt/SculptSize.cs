using System.Text.RegularExpressions;

namespace NeuroStitch.Features.Sculpt;

/// <summary>Recognizes the lists of a mod where the body or its size is picked, by the words in them.</summary>
public static partial class SculptSize
{
    [GeneratedRegex(@"\b(x*s|m|x*l|[a-k]{1,2}[ -]?cups?|small|medium|large|big|huge|size|sizes|body|bodies|chest|breasts?|bust|boobs?|legs?|hips?|thighs?|butt|buff|perky|natural|rue\w*|bibo|yab|yas|lava\w*|neo\w*|uranus|urs|rs|eve|gen3|tbse|hrbody|yiggle|watermelon|teardrop|masc|flat|pecs|cute|firm|bimbo|yet another)\b|rue|bibo|neolithe|lavabod", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    /// <summary>Whether a group of a mod picks the body size, such as Rue, YAB or Lavabod.</summary>
    public static bool IsSizeGroup(string name, string[] options, bool onlyOne)
        => onlyOne && options.Length > 1 && name != ModOptionWriter.GroupName && options.Append(name).Any(n => SizeRegex().IsMatch(n));
}
