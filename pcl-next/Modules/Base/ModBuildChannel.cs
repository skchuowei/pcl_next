namespace PCL
{
    /// <summary>
/// pcl-next 的代号（发布通道）。
/// 
/// 与《分支与发布规范》的六条长期分支一一对应，命名与分类均以该文档为准：
/// <list type="bullet">
/// <item><c>dev</c>      —— 开发版：功能集成主线，产物不对外分发。</item>
/// <item><c>slush</c>    —— 收敛版：功能冻结线，产物只给内部测试。</item>
/// <item><c>alpha</c>    —— 内测版：小范围内测，允许带已知缺陷发布。</item>
/// <item><c>beta</c>     —— 公测版：面向所有用户试跑，只留可容忍缺陷。</item>
/// <item><c>rc</c>       —— 正式版（RC）：对外正式发布，只允许发版与紧急修复。</item>
/// <item><c>snapshot</c> —— 快照版：正式版的 SP 维护线，只出 SP 补丁包。</item>
/// </list>
/// 
/// 代号由 CI 按分支注入编译期常量决定（pcl-next.csproj 的 <c>PclChannel</c> 属性 → DefineConstants）。
/// 本模块是「分支名 ↔ 代号 ↔ 显示名 ↔ 版本位 ↔ 遥测 ↔ 制品名」的唯一事实源，
/// 其它模块一律从这里取值，不得再自行硬编码代号名。
///
/// 2026-12-12 版本号体系改造（《计划-版本号体系改造.md》）：
///   版本名 = <c>2.&lt;大版本号4位&gt;[-&lt;渠道位&gt;&lt;构建号&gt;]</c>，如 <c>2.1010-1205</c>。
///   大版本号 = 3 位周期号 + 1 位修订位（0 = 正式版基号，1~9 = 快照 SP 序号）。
///   渠道位：dev=1 / slush=2 / alpha=4 / beta=6，正式版不打印，快照沿用 dev 的 1。
///   比较规则：先比大版本号，再比渠道位，最后比构建号（正式版只比大版本号）。
/// </summary>
    public static class ModBuildChannel
    {

        /// <summary>
    /// 代号枚举。数值仅用于内部区分，不参与任何版本比较（比较一律走 <see cref="ChannelVersionRank"/>）。
    /// </summary>
        public enum Channels : int
        {
            Dev = 0,
            Slush = 1,
            Alpha = 2,
            Beta = 3,
            Rc = 4,
            Snapshot = 5
        }

        #region 编译期注入

        // 注意：这里的条件编译常量必须带 PCL_CHANNEL_ 前缀。
        // RELEASE / DEBUG 是 .NET SDK 在 Release / Debug 配置下内建定义的常量，
        // 若直接用 RELEASE 做渠道开关，Release 构建下该分支会恒成立，
        // 导致除 alpha / beta 之外的渠道全部被编成正式版。
#if PCL_CHANNEL_ALPHA
        // 内测线（alpha 分支）——《分支与发布规范》§1.3
        public const int ChannelId = 2;
        public const string ChannelCode = "alpha";
        public const string ChannelDisplay = "内测版";
        public const int ChannelVersionDigit = 4;
        public const int ChannelVersionRank = 4;
        public const string ChannelHighestVersionKey = "SystemHighestAlphaVersionReg";
#elif PCL_CHANNEL_BETA
        // 公测线（beta 分支）——《分支与发布规范》§1.4
        public const int ChannelId = 3;
        public const string ChannelCode = "beta";
        public const string ChannelDisplay = "公测版";
        public const int ChannelVersionDigit = 6;
        public const int ChannelVersionRank = 6;
        public const string ChannelHighestVersionKey = "SystemHighestBetaVersionReg";
#elif PCL_CHANNEL_RC
        // 正式发布线（rc 分支）——《分支与发布规范》§1.5
        // 正式版版本名不带渠道位，但比较时仍占最高档位（8）。
        public const int ChannelId = 4;
        public const string ChannelCode = "rc";
        public const string ChannelDisplay = "正式版";
        public const int ChannelVersionDigit = 0;
        public const int ChannelVersionRank = 8;
        public const string ChannelHighestVersionKey = "SystemHighestRcVersionReg";
#elif PCL_CHANNEL_SNAPSHOT
        // 正式版的 SP 维护线（snapshot 分支）——《分支与发布规范》§1.6、§4
        // 快照特殊：版本名沿用 dev 的渠道位 1，靠大版本号末位（SP 序号）与正式版区分。
        public const int ChannelId = 5;
        public const string ChannelCode = "snapshot";
        public const string ChannelDisplay = "正式版";
        public const int ChannelVersionDigit = 1;
        public const int ChannelVersionRank = 1;
        public const string ChannelHighestVersionKey = "SystemHighestRcVersionReg";
#elif PCL_CHANNEL_SLUSH
        // 收敛 / 冻结线（slush 分支）——《分支与发布规范》§1.2
        public const int ChannelId = 1;
        public const string ChannelCode = "slush";
        public const string ChannelDisplay = "收敛版";
        public const int ChannelVersionDigit = 2;
        public const int ChannelVersionRank = 2;
        public const string ChannelHighestVersionKey = "SystemHighestSlushVersionReg";
#else
        // 功能集成主线（dev 分支）——《分支与发布规范》§1.1
        public const int ChannelId = 0;
        public const string ChannelCode = "dev";
        public const string ChannelDisplay = "开发版";
        public const int ChannelVersionDigit = 1;
        public const int ChannelVersionRank = 1;
        public const string ChannelHighestVersionKey = "SystemHighestDevVersionReg";
#endif
        #endregion

        #region 版本名解析 / 编码（2026-12-12）

        /// <summary>版本名格式：主版本 2 + 4 位大版本号 + 可选「-渠道位构建号」。</summary>
        public const string VersionPattern = @"^2\.(?<bs>\d{4})(?:-(?<suffix>\d{3,}))?$";

        /// <summary>
    /// 当前周期的大版本号（4 位 = 3 位周期号 + 1 位修订位），由 scripts\Set-VersionInfo.ps1 写入。
    /// </summary>
        public const int ChannelVersionCodeBase = 101000000;

        /// <summary>解析结果。</summary>
        public struct VersionParts
        {
            public int BaseVersion;   // 4 位大版本号，如 1010
            public int Revision;      // 修订位，0 = 正式版基号，1~9 = SP 序号
            public int Digit;         // 渠道位，0 表示版本名不带渠道位（正式版）
            public int Build;         // 构建号，无后缀时为 0
            public bool HasSuffix;
        }

        /// <summary>
        /// 解析版本名（<c>2.1010-1205</c> / <c>2.1010</c> / <c>2.1011-1205</c>）。
        /// 解析失败返回 false，调用方自行决定降级行为。
        /// </summary>
        public static bool TryParseVersion(string VersionName, out VersionParts Parts)
        {
            Parts = default;
            if (string.IsNullOrWhiteSpace(VersionName))
                return false;
            var m = System.Text.RegularExpressions.Regex.Match(VersionName.Trim(), VersionPattern);
            if (!m.Success)
                return false;
            Parts.BaseVersion = int.Parse(m.Groups["bs"].Value);
            Parts.Revision = Parts.BaseVersion % 10;
            if (m.Groups["suffix"].Success)
            {
                string Suffix = m.Groups["suffix"].Value;
                Parts.HasSuffix = true;
                Parts.Digit = Suffix[0] - '0';
                // 渠道位之后的全部数字即构建号（含前导零，如 105 → 5；11000 → 1000）
                string Rest = Suffix.Substring(1);
                Parts.Build = Rest.Length == 0 ? 0 : int.Parse(Rest);
            }
            return true;
        }

        /// <summary>版本名对应的渠道。正式版返回 Rc；快照（修订位 &gt; 0）返回 Snapshot。</summary>
        public static Channels ChannelOf(VersionParts Parts)
        {
            if (Parts.Revision > 0)
                return Channels.Snapshot;
            if (!Parts.HasSuffix)
                return Channels.Rc;
            switch (Parts.Digit)
            {
                case 1: return Channels.Dev;
                case 2: return Channels.Slush;
                case 4: return Channels.Alpha;
                case 6: return Channels.Beta;
                default: return Channels.Dev;
            }
        }

        /// <summary>渠道对应的比较档位（dev 1 / slush 2 / alpha 4 / beta 6 / 正式 8 / 快照 1）。</summary>
        public static int RankOf(Channels Channel)
        {
            switch (Channel)
            {
                case Channels.Dev: return 1;
                case Channels.Slush: return 2;
                case Channels.Alpha: return 4;
                case Channels.Beta: return 6;
                case Channels.Rc: return 8;
                case Channels.Snapshot: return 1;
                default: return 1;
            }
        }

        /// <summary>
    /// 版本号编码：<c>大版本号 × 100000 + 档位 × 10000 + 构建号</c>。
    /// 与「先比大版本号、再比渠道位、最后比构建号」的字典序等价，
    /// 且整体远高于旧号段（5000–5199），旧产物一律判为更旧。
    /// </summary>
        public static int EncodeVersionCode(int BaseVersion, int Rank, int Build)
        {
            return BaseVersion * 100000 + Rank * 10000 + Build;
        }

        #endregion

        /// <summary>
    /// 当前构建所属的渠道。
    /// </summary>
        public static Channels Channel
        {
            get
            {
                // VB 允许 Integer ↔ 枚举隐式互转，C# 只允许常量 0 隐式转成枚举。
                // dev 渠道的 ChannelId 恰好是 0 才没暴露问题，Alpha/Beta/Rc 等渠道会编译失败，故显式强转。
                return (Channels)ChannelId;
            }
        }

        /// <summary>
    /// 是否为正式通道（正式版及其 SP 修订）。
    /// 正式通道才会启用正式版的帮助条目、整合包内置 PCL 等特权。
    /// </summary>
        public static bool ChannelIsOfficial
        {
            get
            {
                return Channel == Channels.Rc || Channel == Channels.Snapshot;
            }
        }

        /// <summary>
    /// 是否只在内部使用（不对外分发）。
    /// </summary>
        public static bool ChannelIsInternal
        {
            get
            {
                return Channel == Channels.Dev || Channel == Channels.Slush;
            }
        }

        /// <summary>
    /// 快照修订位（版本名 4 位大版本号的末位）：0 = 非快照，1~9 = SP 序号。
    /// </summary>
        public static int ChannelPatchNumber
        {
            get
            {
                ModBuildChannel.VersionParts Parts;
                if (TryParseVersion(ModBase.VersionBaseName, out Parts))
                    return Parts.Revision;
                return 0;
            }
        }

        /// <summary>
    /// SP 渠道的序号标注，例如「（SP1）」；其余渠道为空。
    /// </summary>
        public static string ChannelSpSuffix
        {
            get
            {
                if (Channel == Channels.Snapshot && ChannelPatchNumber > 0)
                    return $"（SP{ChannelPatchNumber}）";
                return "";
            }
        }

        /// <summary>
    /// 制品名（不含扩展名）。格式见《分支与发布规范》§5.3：PCL-版本名-代号。
    /// 版本名已自带渠道位，代号只作人读区分。
    /// </summary>
        public static string ChannelArtifactName
        {
            get
            {
                string Suffix = ChannelCode;
                if (Channel == Channels.Snapshot)
                    Suffix = ChannelPatchNumber > 0 ? "SP" + ChannelPatchNumber.ToString() : "SP";
                return $"PCL-{ModBase.VersionBaseName}-{Suffix}";
            }
        }

    }
}