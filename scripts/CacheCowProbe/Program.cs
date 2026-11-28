using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CacheCow.Client;
using CacheCow.Client.FileCacheStore;
using CacheCow.Common;

namespace PCL
{
    internal static class StoreProof
    {
        private const string Url = "https://bmclapi2.bangbang93.com/forge/promos-1.20";
        private const string Body = "[{\"_id\":\"59685514433f993503c1d9bc\",\"name\":\"1.10.2-latest\"}]";

        private static HttpResponseMessage Build()
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, Url)
            };
            // 与 2026-11-22 日志里真实缓存条目的头部一致（Via 值是 WAF 给的，不符合 Via 语法）
            resp.Headers.TryAddWithoutValidation("Date", DateTimeOffset.Now.ToString("R"));
            resp.Headers.TryAddWithoutValidation("Connection", "keep-alive");
            resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"");
            resp.Headers.TryAddWithoutValidation("X-Powered-By", "Express");
            resp.Headers.TryAddWithoutValidation("x-req-node", "bmclapi-2011482");
            resp.Headers.TryAddWithoutValidation("Server", "WAFPRO");
            resp.Headers.TryAddWithoutValidation("X-Cache-Status", "HIT from L1:147");
            resp.Headers.TryAddWithoutValidation("Via", "L1:147");
            resp.Headers.TryAddWithoutValidation("ETag", "W/\"f665-OrxJSGu8TdqiMrIdT2QxhZtetAY\"");
            resp.Headers.TryAddWithoutValidation("Cache-Control", "public, max-age=3600");

            var sc = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(Body)));
            sc.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");
            resp.Content = sc;
            resp.Headers.TransferEncodingChunked = true;
            resp.Headers.TransferEncodingChunked = false; // 模拟 HttpClient 已解块后的状态
            return resp;
        }

        /// <summary>修复前的写法：只清 Transfer-Encoding。</summary>
        private sealed class OldStore : ICacheStore
        {
            private readonly ICacheStore _inner;
            public OldStore(ICacheStore inner) => _inner = inner;
            public async Task<HttpResponseMessage> GetValueAsync(CacheKey key)
            {
                // 与修复前的实现一致：读失败就当作未命中（真实代码在这里写一条 Warn 日志）
                try { return await _inner.GetValueAsync(key); }
                catch (Exception ex)
                {
                    Console.WriteLine("[old] 读缓存抛异常（真实实现会吞掉并记 Warn）：" + ex.GetType().Name + ": " + ex.Message);
                    return null;
                }
            }
            public Task AddOrUpdateAsync(CacheKey key, HttpResponseMessage response)
            {
                if (response?.Headers.TransferEncodingChunked.GetValueOrDefault() == true)
                    response.Headers.TransferEncodingChunked = false;
                return _inner.AddOrUpdateAsync(key, response);
            }
            public Task<bool> TryRemoveAsync(CacheKey key) => _inner.TryRemoveAsync(key);
            public Task ClearAsync() => _inner.ClearAsync();
            public void Dispose() { }
        }

        private static async Task<int> Run(string name, Func<ICacheStore, ICacheStore> wrap, bool expectHit)
        {
            var dir = Path.Combine(Path.GetTempPath(), "ccdiag2", name);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);

            var inner = new FileStore(dir);
            var store = wrap(inner);
            var key = new CacheKey(Url, new[] { "*/*" });

            await store.AddOrUpdateAsync(key, Build());
            var file = Directory.GetFiles(dir).FirstOrDefault();
            var cached = file is null ? "" : Encoding.UTF8.GetString(File.ReadAllBytes(file));

            HttpResponseMessage hit;
            try { hit = await store.GetValueAsync(key); }
            catch (Exception ex) { Console.WriteLine("[" + name + "] GetValueAsync 抛异常：" + ex.GetType().Name + ": " + ex.Message); return 1; }

            var body = hit is null ? "" : await hit.Content.ReadAsStringAsync();
            bool hasVia = cached.Contains("Via:");
            bool hasConn = cached.Contains("Connection:");
            Console.WriteLine("[" + name + "] 命中=" + (hit is not null) + " 正文一致=" + (body == Body) + " 缓存含Via=" + hasVia + " 缓存含Connection=" + hasConn);
            var ok = expectHit ? (hit is not null && body == Body) : hit is null;
            Console.WriteLine("[" + name + "] 结果=" + (ok ? "符合预期" : "不符合预期"));
            return ok ? 0 : 1;
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Calls++;
                return Task.FromResult(Build());
            }
        }

        private static async Task<int> RunClientPipeline()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ccdiag2", "client");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);

            var handler = new FakeHandler();
            var client = ClientExtensions.CreateClient(new ResilientCacheStore(new FileStore(dir)), handler);

            string first, second;
            try
            {
                first = await (await client.GetAsync(Url)).Content.ReadAsStringAsync();
                second = await (await client.GetAsync(Url)).Content.ReadAsStringAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[client] 请求抛异常：" + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }

            var file = Directory.GetFiles(dir).FirstOrDefault();
            var cached = file is null ? "" : Encoding.UTF8.GetString(File.ReadAllBytes(file));
            bool hasVia = cached.Contains("Via:");
            Console.WriteLine("[client] 第一次=" + (first == Body) + " 第二次=" + (second == Body) + " 网络请求次数=" + handler.Calls + " 缓存含Via=" + hasVia);
            var ok = first == Body && second == Body && handler.Calls == 1 && !hasVia;
            Console.WriteLine("[client] 结果=" + (ok ? "符合预期（第二次命中缓存，且不再带 Via）" : "不符合预期"));
            return ok ? 0 : 1;
        }

        public static async Task<int> Main()
        {
            Console.WriteLine("== 1. 修复前（对照）==");
            var a = await Run("old", s => new OldStore(s), expectHit: false);
            Console.WriteLine("== 2. 修复后（当前 ResilientCacheStore 源文件）==");
            var b = await Run("new", s => new ResilientCacheStore(s), expectHit: true);
            Console.WriteLine("== 3. 走 CacheCow 客户端完整链路（两次 GET）==");
            var c = await RunClientPipeline();
            Console.WriteLine("== 汇总 ==");
            Console.WriteLine("修复前复现=" + (a == 0) + "  修复后通过=" + (b == 0) + "  客户端链路通过=" + (c == 0));
            return (a == 0 && b == 0 && c == 0) ? 0 : 1;
        }
    }
}

