namespace Chuanshu;

sealed class FeiqProtocol(Settings settings) : IpmsgProtocolBase(settings)
{
    public override string Id => "feiq";
    public override string Family => "feiq";
    public override string DisplayName => "飞秋";
    public override int Priority => 16;

    protected override string ConfigSection => "feiq";
    protected override string DefaultPlatformName => "FeiQ";

    string Mac12Hex
    {
        get
        {
            var hex = new string(Config.Mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
            return hex.Length >= 12 ? hex[..12] : hex.PadRight(12, '0');
        }
    }

    protected override string MyVersion => $"1_lbt4_10#32499#{Mac12Hex}#0#0#0#4001#9";

    internal override int MatchVersionScore(string version) =>
        version.Contains("_lbt", StringComparison.OrdinalIgnoreCase) ? 100 :
        version.Contains("iptux", StringComparison.OrdinalIgnoreCase) ? 0 : 10;
}
