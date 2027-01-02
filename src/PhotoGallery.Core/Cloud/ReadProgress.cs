using System.Globalization;

namespace PhotoGallery.Core.Cloud;

/// <summary>
/// What the status bar says while tags, then people, are read from OneDrive: which of the steps this is (so a count
/// starting again from nothing isn't taken for the read starting over), and how far through it is, going by how many
/// there were the last time it was read to the end.
/// </summary>
public static class ReadProgress
{
    /// <param name="step">This step, from 1.</param>
    /// <param name="steps">How many steps this read has in all.</param>
    /// <param name="doing">"reading tags".</param>
    /// <param name="read">How many have been read so far; null before the first.</param>
    /// <param name="lastTotal">How many there were last time, if it has been read to the end before.</param>
    /// <param name="things">"files in OneDrive": what is counted, which is all of OneDrive, more than the library holds.</param>
    public static string Text(int step, int steps, string doing, int? read, int? lastTotal, string things)
    {
        var culture = CultureInfo.CurrentCulture;
        var text = steps > 1 ? $"OneDrive, step {step} of {steps}: {doing}…" : $"OneDrive: {doing}…";
        if (read is not { } done) return step < steps ? $"{text} ({Next(step, steps)})" : text;
        text += $" {done.ToString("N0", culture)}";
        if (lastTotal is > 0 and var total)
        {
            // There may be more than last time: never "100%" while it's still reading.
            var percent = Math.Min(99, (int)(100L * done / total));
            text += $" of about {total.ToString("N0", culture)} {things} ({percent}%)";
        }
        else text += $" {things}";
        return text;
    }

    private static string Next(int step, int steps) => steps - step == 1 ? "one more step follows" : $"{steps - step} more steps follow";
}
