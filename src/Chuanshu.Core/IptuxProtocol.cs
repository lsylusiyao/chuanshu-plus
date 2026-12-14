namespace Chuanshu;

sealed class IptuxProtocol(Settings settings) : IpmsgProtocolBase(settings)
{
    const string ChuanshuPlusPrefix = "1_iptux_chuanshu-plus_";

    public override string Id => "iptux";
    public override string Family => "iptux";
    public override string DisplayName => "iptux";
    public override int Priority => 15;

    protected override string ConfigSection => "iptux";
    protected override string MyVersion => ChuanshuPlusPrefix + Config.Uuid;
    protected override string DefaultPlatformName => "iptux";

    internal override int MatchVersionScore(string version) =>
        version.Contains("iptux", StringComparison.OrdinalIgnoreCase) ? 100 :
        version.Contains("_lbt", StringComparison.OrdinalIgnoreCase) ? 0 : 5;

    protected override string ExtractAppId(string version, List<(int Offset, int Length)> segments, byte[] buffer)
    {
        if (version.StartsWith(ChuanshuPlusPrefix, StringComparison.Ordinal))
            return version[ChuanshuPlusPrefix.Length..];
        return base.ExtractAppId(version, segments, buffer);
    }
}
