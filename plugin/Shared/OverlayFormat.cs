namespace FlyBrainTrauma;

internal static class OverlayFormat
{
    public const uint Number = 1;
    public static readonly string Version = typeof(OverlayFormat).Assembly.GetName().Version!.ToString();

    public static string? Mismatch(uint format, string version) => format == Number ? null :
        $"Server runs FlyBrainTrauma {version}, you have {Version}. The HUD needs the same version on both.";
}
