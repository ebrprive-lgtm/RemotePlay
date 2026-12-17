namespace RemotePlay.Helpers;

public static class VideoFramingMapper
{
    public const string Fit = "fit";
    public const string Fill = "fill";
    public const string Original = "original";

    public static bool TryNormalize(string? value, out string framing)
    {
        framing = value?.Trim().ToLowerInvariant() switch
        {
            Fit => Fit,
            Fill => Fill,
            Original => Original,
            _ => string.Empty
        };

        return framing.Length > 0;
    }

    public static double GetScale(
        string? framing,
        double videoWidth,
        double videoHeight,
        double viewportWidth,
        double viewportHeight)
    {
        if (videoWidth <= 0 || videoHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
            return 1;

        var widthScale = viewportWidth / videoWidth;
        var heightScale = viewportHeight / videoHeight;
        var fitScale = Math.Min(widthScale, heightScale);
        if (fitScale <= 0)
            return 1;

        return framing switch
        {
            Fill => Math.Max(widthScale, heightScale) / fitScale,
            Original => 1 / fitScale,
            _ => 1
        };
    }
}
