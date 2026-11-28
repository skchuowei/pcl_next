using System;
using System.Net.Http;
using System.Threading.Tasks;
using CacheCow.Common;
using MeloongCore;

namespace PCL
{

    /// <summary>
/// 给 CacheCow 的缓存存储加两层保护，避免缓存问题直接变成请求失败。
/// <para>
/// 1. 写入前剥掉「逐跳（hop-by-hop）」与代理节点相关的响应头。
///    这些头只对本次连接有意义，缓存表示里不需要；其中一部分还会让读回直接失败：
///    实测 BMCLAPI（WAF 前置）会带 <c>Via: L1:147</c>，该值不符合 Via 头语法，
///    CacheCow 读回时抛 <c>InvalidOperationException: Error parsing HTTP message header byte N</c>，
///    于是每次启动都重复「读到坏条目 → 删除 → 重新请求 → 又写坏一条」，
///    缓存对这类接口永久失效（2026-11-22 日志四个会话各报一次，字节位置 517/527 依次变化）。
/// </para>
/// <para>
///     ~~旧结论：去掉 Transfer-Encoding 就能修好~~ 该判断经 2026-11-27 实测否定：
///    用 CacheCow 2.13.1 直接存取，正文有/无 Content-Length 都能正常读回，
///    唯一会失败的是带非法 <c>Via</c> 值的情形。Transfer-Encoding 仍然一并剥掉，
///    因为缓存里存的是已解块实体，留着它反而与正文格式不符。
/// </para>
/// <para>
/// 2. 读取缓存抛异常时，删除该条目并返回 Nothing（视为未命中），让请求改走网络重取。
/// </para>
/// </summary>
    internal sealed class ResilientCacheStore : ICacheStore, IDisposable
    {

        private readonly ICacheStore Inner;

        public ResilientCacheStore(ICacheStore Store)
        {
            if (Store is null)
                throw new ArgumentNullException(nameof(Store));
            Inner = Store;
        }

        public Task<HttpResponseMessage> GetValueAsync(CacheKey Key)
        {
            return GetValueCoreAsync(Key);
        }

        private async Task<HttpResponseMessage> GetValueCoreAsync(CacheKey Key)
        {
            Exception FailReason = null;
            try
            {
                return await Inner.GetValueAsync(Key).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailReason = ex; // VB 不允许在 Catch 里 Await，先记下来，出去再处理
            }
            // 缓存文件损坏、格式与当前 CacheCow 版本不兼容等：清掉这条，当作未命中
            try
            {
                await Inner.TryRemoveAsync(Key).ConfigureAwait(false);
            }
            catch
            {
                // 删除失败也不影响主流程，下次还会再试
            }
            try
            {
                Logger.Warn(FailReason, $"丢弃无法解析的 HTTP 缓存（{Key}）");
            }
            catch
            {
                // 日志系统尚未就绪时忽略
            }
            return null;
        }

        /// <summary>
        /// 写入缓存前要剥掉的响应头：逐跳字段 + 代理节点字段。
        /// 它们只描述「这一跳」，对缓存表示没有意义；其中 Via 的非法值还会让读回直接抛异常。
        /// </summary>
        private static readonly string[] CachedResponseDroppedHeaders =
            ["Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Transfer-Encoding", "Trailer", "Upgrade", "TE", "Via"];

        public Task AddOrUpdateAsync(CacheKey Key, HttpResponseMessage Response)
        {
            if (Response is not null)
            {
                // 正文已被 HttpClient 解块，头里再留 chunked 与实体格式不符（即便它本身不是读回失败的原因）
                Response.Headers.TransferEncodingChunked = false;
                foreach (string HeaderName in CachedResponseDroppedHeaders)
                {
                    try
                    {
                        Response.Headers.Remove(HeaderName);
                    }
                    catch
                    {
                        // 个别头的删除可能因解析状态抛异常，删不掉也不能让整次请求失败
                    }
                }
            }
            return Inner.AddOrUpdateAsync(Key, Response);
        }

        public Task<bool> TryRemoveAsync(CacheKey Key)
        {
            return Inner.TryRemoveAsync(Key);
        }

        public Task ClearAsync()
        {
            return Inner.ClearAsync();
        }

        public void Dispose()
        {
            IDisposable DisposableInner = Inner as IDisposable;
            DisposableInner?.Dispose();
        }

    }
}