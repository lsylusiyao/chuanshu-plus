using System.Text;

namespace Chuanshu;

sealed class FeiqProtocol(Settings settings) : IpmsgProtocolBase(settings)
{
    public override string Id => "feiq";
    public override string Family => "feiq";
    public override string DisplayName => "飞秋";
    public override int Priority => 16;

    protected override string ConfigSection => "feiq";
    protected override string DefaultPlatformName => "FeiQ";

    // 飞秋（FeiQ 2013/2.4 等）按系统 ANSI 代码页（中文 Windows 为 GBK/CP936）收发中文，
    // 且不上报 UTF-8 编码声明。若按 UTF-8 发送，对方收到会显示乱码；
    // 因此未显式配置 encoding 时统一使用系统 ANSI，收到对端声明 utf-8 时仍按声明解码。
    protected override Encoding MyEncoding
    {
        get
        {
            string configured = Config.Value(ConfigSection, "encoding", "");
            if (!string.IsNullOrWhiteSpace(configured) &&
                !configured.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
                !configured.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                return ResolveEncoding(configured);
            // 非 Windows 没有 ANSI 代码页；Linux 上飞秋客户端极少，退回 gb18030 即可与 Windows 端互通
            return SystemAnsiEncoding() ?? ResolveEncoding("gb18030");
        }
    }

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
