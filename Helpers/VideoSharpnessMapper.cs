using System;

namespace RemotePlay.Helpers;

public readonly record struct VideoSharpnessSettings(bool Enabled, double Sigma);

public static class VideoSharpnessMapper
{
    public const string FilterChain = "sharpen,sharpen";

    public static VideoSharpnessSettings Map(double sharpness)
    {
        var normalized = Math.Clamp(double.IsFinite(sharpness) ? sharpness : 0, 0, 1);
        return new VideoSharpnessSettings(normalized > 0.001, normalized * 2);
    }
}
