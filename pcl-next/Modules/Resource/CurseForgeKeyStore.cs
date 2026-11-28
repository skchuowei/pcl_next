using System;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// CurseForge API Key 的本机存储。
    /// <para/>
    /// 取值优先级：环境变量 <c>PCL_CURSEFORGE_API_KEY</c>（便于 CI / 高级用户覆盖）→ 本机注册表。
    /// 注册表位置与启动器其它设置同源：<c>HKEY_CURRENT_USER\Software\{ModSecret.RegFolder}</c>，
    /// 值名 <c>CurseForgeApiKey</c>（REG_SZ）。
    /// <para/>
    /// 首次使用 CurseForge 源且两处都没有 Key 时，由 <see cref="ResourceSourceGate"/> 引导用户前往
    /// 官方控制台申请并粘贴一次，写入注册表；之后每次启动直接读取，不再打扰用户。
    /// 日志与异常信息均不包含 Key 明文。
    /// </summary>
    internal static class CurseForgeKeyStore
    {
        /// <summary>Key 存放的注册表目录（与启动器设置同一分支）。</summary>
        public const string RegistryFolder = @"HKEY_CURRENT_USER\Software\" + ModSecret.RegFolder;

        /// <summary>Key 在注册表中的值名。</summary>
        public const string RegistryEntry = "CurseForgeApiKey";

        /// <summary>Key 的最小合理长度；官方 Key 为长串，过短视为误粘贴。</summary>
        private const int MinLength = 8;

        /// <summary>Key 的最大合理长度，防止把整段说明文字粘进来。</summary>
        private const int MaxLength = 128;

        /// <summary>
        /// 读取当前生效的 Key：环境变量优先，其次注册表；都没有时返回 <c>null</c>。
        /// </summary>
        public static string Resolve()
        {
            var FromEnvironment = Environment.GetEnvironmentVariable("PCL_CURSEFORGE_API_KEY");
            if (IsPlausible(FromEnvironment))
                return FromEnvironment.Trim();

            try
            {
                var Stored = RegistryUtils.TryRead(RegistryFolder, RegistryEntry, null);
                var Text = Stored?.ToString();
                if (IsPlausible(Text))
                    return Text.Trim();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取注册表中的 CurseForge API Key 失败");
            }
            return null;
        }

        /// <summary>
        /// 把 Key 写入注册表。写入失败只记日志，不抛出（调用方据此给出提示）。
        /// </summary>
        /// <returns>是否写入成功。</returns>
        public static bool Save(string Key)
        {
            if (!IsPlausible(Key))
                return false;
            try
            {
                RegistryUtils.Write(RegistryFolder, RegistryEntry, Key.Trim());
                Logger.Info("CurseForge API Key 已写入本机注册表，后续启动将直接读取");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "写入 CurseForge API Key 到注册表失败", LogBehavior.Toast);
                return false;
            }
        }

        /// <summary>删除注册表中的 Key（环境变量不受影响）。</summary>
        public static bool Clear()
        {
            try
            {
                RegistryUtils.Delete(RegistryFolder, RegistryEntry);
                Logger.Info("已清除本机注册表中的 CurseForge API Key");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "清除注册表中的 CurseForge API Key 失败");
                return false;
            }
        }

        /// <summary>判断文本是否像一个可用的 Key（去空白后长度合理且内部无空白）。</summary>
        public static bool IsPlausible(string Key)
        {
            if (string.IsNullOrWhiteSpace(Key))
                return false;
            var Text = Key.Trim();
            if (Text.Length < MinLength || Text.Length > MaxLength)
                return false;
            foreach (var Ch in Text)
            {
                if (char.IsWhiteSpace(Ch))
                    return false;
            }
            return true;
        }
    }
}
