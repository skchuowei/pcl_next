#!/usr/bin/env python3
"""
Cloudflare DNS API 的本地假服务（pcl-next DDNS 联调用，只实现用到的四个接口）

为什么需要它
------------
DDNS 一旦配错就是往真实 DNS 写脏数据。这个假服务把 Cloudflare v4 的最小行为
（查 zone、查 AAAA 记录、改记录、建记录）复刻出来，本地就能验证：
请求字段对不对、鉴权头带没带、幂等（第二次不再写）成不成立。

用法
----
    python3 ddns_mock.py --port 18081 --token test-token --zone example.com

    # 另开一个终端跑启动器自检
    PCL_DDNS_PROVIDER=cloudflare
    PCL_DDNS_API_BASE=http://127.0.0.1:18081
    PCL_DDNS_TOKEN=test-token
    PCL_DDNS_ZONE=example.com
    PCL_DDNS_RECORD=mc.example.com
    PCL_DDNS_TEST_ADDRESS=240e:3b0:1:2::5
    pcl-next.exe --link-ipv6-ddns-test

状态保存在内存里，重启即清空；也可以 GET /__state 直接看当前记录。
"""

import argparse
import json
import re
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STATE = {
    "zones": {},      # name -> id
    "records": {}     # id -> {"id","name","type","content","ttl","proxied"}
}
CFG = {"token": "", "zone": "example.com"}
WRITE_LOG = []


def _reply(handler, code, payload):
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    handler.send_response(code)
    handler.send_header("Content-Type", "application/json; charset=utf-8")
    handler.send_header("Content-Length", str(len(body)))
    handler.end_headers()
    handler.wfile.write(body)


def _error(handler, code, message, cf_code=1000):
    _reply(handler, code, {"success": False, "errors": [{"code": cf_code, "message": message}], "result": None})


def _authorized(handler):
    if not CFG["token"]:
        return True
    header = handler.headers.get("Authorization") or ""
    return header.strip() == f"Bearer {CFG['token']}"


class Handler(BaseHTTPRequestHandler):
    server_version = "cf-ddns-mock/1.0"

    def log_message(self, fmt, *args):
        print("[%s] %s" % (time.strftime("%H:%M:%S"), fmt % args), flush=True)

    # ---------- 内部路由 ----------
    def do_GET(self):
        try:
            self._route_get()
        except Exception as ex:
            _reply(self, 500, {"success": False, "errors": [{"code": 0, "message": f"{type(ex).__name__}: {ex}"}]})

    def do_PUT(self):
        self._handle_write("PUT")

    def do_POST(self):
        self._handle_write("POST")

    def _route_get(self):
        path = self.path.split("?")[0]

        if path == "/__state":
            _reply(self, 200, {
                "records": list(STATE["records"].values()),
                "writes": WRITE_LOG,
                "zones": STATE["zones"],
            })
            return

        if not _authorized(self):
            _error(self, 401, "Invalid API Token", 10000)
            return

        query = {}
        if "?" in self.path:
            for pair in self.path.split("?", 1)[1].split("&"):
                if "=" in pair:
                    k, v = pair.split("=", 1)
                    query[k] = v

        if path == "/client/v4/zones" or path == "/zones":
            name = query.get("name", "")
            zone_id = STATE["zones"].get(name)
            if zone_id is None:
                _reply(self, 200, {"success": True, "errors": [], "result": []})
            else:
                _reply(self, 200, {"success": True, "errors": [],
                                   "result": [{"id": zone_id, "name": name}]})
            return

        match = re.fullmatch(r"(?:/client/v4)?/zones/([^/]+)/dns_records", path)
        if match:
            zone_id, name, rtype = match.group(1), query.get("name", ""), query.get("type", "")
            items = [r for r in STATE["records"].values()
                     if r["zone"] == zone_id
                     and (not name or r["name"] == name)
                     and (not rtype or r["type"] == rtype)]
            _reply(self, 200, {"success": True, "errors": [], "result": items})
            return

        _reply(self, 404, {"success": False, "errors": [{"code": 7003, "message": "no route"}]})

    def _handle_write(self, method):
        try:
            length = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(length).decode("utf-8")) if length else {}
        except Exception:
            _error(self, 400, "bad json", 6003)
            return

        if not _authorized(self):
            _error(self, 401, "Invalid API Token", 10000)
            return

        path = self.path.split("?")[0]
        match = re.fullmatch(r"(?:/client/v4)?/zones/([^/]+)/dns_records(?:/([^/]+))?", path)
        if not match:
            _error(self, 404, "no route", 7003)
            return

        zone_id, record_id = match.group(1), match.group(2)
        if body.get("type") != "AAAA":
            _error(self, 400, "mock only supports AAAA", 9005)
            return
        if body.get("proxied") is True:
            _error(self, 400, "proxied must be false for MC", 9006)
            return

        WRITE_LOG.append({"method": method, "zone": zone_id, "record": record_id,
                          "name": body.get("name"), "content": body.get("content"),
                          "ttl": body.get("ttl"), "proxied": body.get("proxied")})

        if method == "PUT":
            existing = STATE["records"].get(record_id)
            if existing is None:
                _error(self, 404, "record not found", 81044)
                return
            existing["content"] = body.get("content")
            existing["ttl"] = body.get("ttl", existing.get("ttl"))
            _reply(self, 200, {"success": True, "errors": [], "result": existing})
            return

        new_id = "rec%03d" % (len(STATE["records"]) + 1)
        record = {
            "id": new_id, "zone": zone_id, "name": body.get("name"), "type": "AAAA",
            "content": body.get("content"), "ttl": body.get("ttl", 1), "proxied": False,
        }
        STATE["records"][new_id] = record
        _reply(self, 200, {"success": True, "errors": [], "result": record})


def main():
    parser = argparse.ArgumentParser(description="Cloudflare 假 DNS 服务（DDNS 联调）")
    parser.add_argument("--port", type=int, default=18081)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--token", default="test-token")
    parser.add_argument("--zone", default="example.com")
    args = parser.parse_args()

    CFG["token"] = args.token
    CFG["zone"] = args.zone
    STATE["zones"][args.zone] = "zone001"

    server = ThreadingHTTPServer((args.host, args.port), Handler)
    print(f"假 Cloudflare 已启动 http://{args.host}:{args.port}（zone={args.zone}，token={'已' if args.token else '未'}校验）", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("已停止", flush=True)
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
