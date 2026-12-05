#!/usr/bin/env python3
"""
IPv6 回连探测服务（pcl-next 参考实现，约 200 行，只用 Python 标准库）

用途
----
启动器只能证明「地址绑在本机」，证明不了「外面能连进来」。本服务从公网侧
主动连一次客户端上报的 [地址]:端口，把结果回报给启动器，作为唯一的「真的能进」证据。

协议（与 pcl-next 的 ModLinkIpv6Probe 客户端一致）
-------------------------------------------------
POST /probe        {"endpoint":"[240e::1]:25565","token":"..."}  → {"id":"a1b2c3"}
GET  /probe/<id>                                                 → {"state":"pending|ok|fail","rtt_ms":12,"detail":"..."}

部署
----
    python3 probe_server.py --port 8080 --token 换成你自己的口令
    # 或者用环境变量：PROBE_TOKEN=xxx python3 probe_server.py

客户端侧设置两个环境变量即可启用：
    PCL_IPV6_PROBE_URL=http://<本服务公网地址>:8080
    PCL_IPV6_PROBE_TOKEN=<同一个口令>

安全
----
- 只允许探测 IPv6 地址，且拒绝私有/回环/链路本地/ULA，避免被当成内网扫描器；
- 令牌不匹配直接 403；
- 每次探测只做 TCP 建连（可选 MC 状态握手），不转发任何数据；
- 任务结果在内存里保留 10 分钟后清理。
"""

import argparse
import ipaddress
import json
import os
import re
import socket
import struct
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

TASK_TTL_SECONDS = 600
MAX_TASKS = 2000

_tasks = {}
_tasks_lock = threading.Lock()
_token = ""
_allow_loopback = False


def _prune():
    """清理过期任务，避免内存无限增长。"""
    now = time.time()
    with _tasks_lock:
        expired = [k for k, v in _tasks.items() if now - v["created"] > TASK_TTL_SECONDS]
        for key in expired:
            _tasks.pop(key, None)
        # 仍然过多时按创建时间淘汰最旧的
        if len(_tasks) > MAX_TASKS:
            ordered = sorted(_tasks.items(), key=lambda kv: kv[1]["created"])
            for key, _ in ordered[: len(_tasks) - MAX_TASKS]:
                _tasks.pop(key, None)


def parse_endpoint(text, allow_loopback=False):
    """
    解析 [IPv6]:port。拒绝 IPv4、回环、链路本地、ULA、私网，
    只保留真正的全局单播地址（2000::/3）。
    allow_loopback 仅供本机联调（让服务端去连 ::1），生产环境保持关闭。
    """
    if not text or not isinstance(text, str):
        raise ValueError("endpoint 为空")
    text = text.strip()
    match = re.fullmatch(r"\[([0-9a-fA-F:%.]+)\]:(\d{1,5})", text)
    if not match:
        raise ValueError("endpoint 必须形如 [240e::1]:25565")
    raw_addr, raw_port = match.group(1), int(match.group(2))
    raw_addr = raw_addr.split("%")[0]  # 去掉 zone
    addr = ipaddress.IPv6Address(raw_addr)

    if not (1 <= raw_port <= 65535):
        raise ValueError("端口超出范围")
    if not allow_loopback:
        if addr.is_loopback or addr.is_link_local or addr.is_multicast:
            raise ValueError("不接受回环/链路本地/组播地址")
        # fc00::/7（ULA）在 Python 里归入 is_private，这里再显式判一次，避免不同版本行为差异
        if addr.is_private or (addr.packed[0] & 0xFE) == 0xFC:
            raise ValueError("不接受内网地址（ULA）")
        if not addr in ipaddress.IPv6Network("2000::/3"):
            raise ValueError("只接受全局单播地址（2000::/3）")
    return str(addr), raw_port


def mc_handshake(addr, port, timeout=5.0):
    """
    只做 TCP 建连即算成功；成功后再补一次 Minecraft 状态握手，用来区分
    「端口开着但不是 MC」和「确实是 MC 服务端」。握手失败不影响 ok 结论，只写进 detail。
    """
    begin = time.perf_counter()
    sock = socket.socket(socket.AF_INET6, socket.SOCK_STREAM)
    sock.settimeout(timeout)
    try:
        sock.connect((addr, port, 0, 0))
        rtt = int((time.perf_counter() - begin) * 1000)

        detail = "TCP 建连成功"
        try:
            # 握手包：packet_id=0, protocol=-1(状态探测), address, port, next_state=1
            host_bytes = b"\x00\x00"  # 空主机名，部分服务端对域名有校验，空值最安全
            port_bytes = struct.pack(">H", port)
            payload = b"\x00" + b"\xff\xff\xff\xff\xff\x0f" + _varint(len(host_bytes)) + host_bytes + port_bytes + b"\x01"
            sock.sendall(_varint(len(payload)) + payload)
            sock.settimeout(2.0)
            first = sock.recv(1)
            detail = "TCP 建连成功，MC 握手有响应" if first else "TCP 建连成功，但 MC 握手无响应"
        except Exception as ex:  # 握手失败不影响连通性结论
            detail = f"TCP 建连成功，MC 握手未完成（{type(ex).__name__}）"

        return True, rtt, detail
    finally:
        try:
            sock.close()
        except Exception:
            pass


def _varint(value):
    out = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        if value:
            out.append(byte | 0x80)
        else:
            out.append(byte)
            return bytes(out)


def run_probe(task_id, addr, port, timeout):
    """后台线程：探测一次并写回结果。"""
    try:
        ok, rtt, detail = mc_handshake(addr, port, timeout)
        state = "ok" if ok else "fail"
    except Exception as ex:
        ok, rtt, state = False, -1, "fail"
        detail = f"{type(ex).__name__}: {ex}"
    with _tasks_lock:
        task = _tasks.get(task_id)
        if task is not None:
            task.update({"state": state, "rtt_ms": rtt, "detail": detail})


class V6Server(ThreadingHTTPServer):
    """
    HTTPServer 默认是 AF_INET，绑 :: / ::1 会直接 getaddrinfo 失败。
    这里显式换成 AF_INET6；双栈监听靠系统的 IPV6_V6ONLY=0 默认值（Windows/Linux 均如此）。
    """
    address_family = socket.AF_INET6
    daemon_threads = True


class Handler(BaseHTTPRequestHandler):
    server_version = "pclnext-ipv6-probe/1.0"

    def log_message(self, fmt, *args):  # 简化日志，避免刷屏
        print("[%s] %s" % (time.strftime("%H:%M:%S"), fmt % args), flush=True)

    def _send(self, code, payload):
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        # 任何未预料的异常都必须变成一个 500 JSON，不能直接把连接断掉——
        # 客户端看到的是「响应提前结束」，比明确的错误码难排查得多。
        try:
            self._handle_post()
        except Exception as ex:
            try:
                self._send(500, {"error": f"{type(ex).__name__}: {ex}"})
            except Exception:
                pass

    def _handle_post(self):
        if not self.path.startswith("/probe"):
            self._send(404, {"error": "not found"})
            return

        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0 or length > 4096:
            self._send(400, {"error": "body 长度不合法"})
            return

        try:
            data = json.loads(self.rfile.read(length).decode("utf-8"))
        except Exception:
            self._send(400, {"error": "body 不是合法 JSON"})
            return

        if _token and data.get("token") != _token:
            self._send(403, {"error": "令牌不匹配"})
            return

        try:
            addr, port = parse_endpoint(data.get("endpoint"), _allow_loopback)
        except ValueError as ex:
            self._send(400, {"error": str(ex)})
            return

        _prune()
        task_id = uuid.uuid4().hex[:12]
        with _tasks_lock:
            _tasks[task_id] = {
                "state": "pending",
                "rtt_ms": -1,
                "detail": "探测进行中",
                "created": time.time(),
                "endpoint": data.get("endpoint"),
            }

        threading.Thread(target=run_probe, args=(task_id, addr, port, 5.0), daemon=True).start()
        self._send(200, {"id": task_id})

    def do_GET(self):
        try:
            self._handle_get()
        except Exception as ex:
            try:
                self._send(500, {"error": f"{type(ex).__name__}: {ex}"})
            except Exception:
                pass

    def _handle_get(self):
        if not self.path.startswith("/probe/"):
            self._send(404, {"error": "not found"})
            return
        task_id = unquote(self.path[len("/probe/"):])
        with _tasks_lock:
            task = _tasks.get(task_id)
            snapshot = dict(task) if task else None

        if snapshot is None:
            self._send(404, {"error": "任务不存在或已过期"})
            return

        snapshot.pop("created", None)
        snapshot.pop("endpoint", None)
        self._send(200, snapshot)


def main():
    global _token, _allow_loopback
    parser = argparse.ArgumentParser(description="pcl-next IPv6 回连探测服务")
    parser.add_argument("--host", default="::", help="监听地址，默认 :: （双栈）")
    parser.add_argument("--port", type=int, default=8080)
    parser.add_argument("--token", default=os.environ.get("PROBE_TOKEN", ""))
    parser.add_argument("--allow-loopback", action="store_true",
                        help="仅本机联调用：允许探测 ::1，生产环境不要开")
    args = parser.parse_args()

    _token = args.token
    _allow_loopback = args.allow_loopback
    if not _token:
        print("警告：未设置令牌，任何能访问本服务的人都能让它去连任意公网 IPv6 地址。", flush=True)

    host = args.host.strip()
    if host.startswith("[") and host.endswith("]"):
        host = host[1:-1]

    server = V6Server((host, args.port), Handler)
    print(f"探测服务已启动：http://[{host}]:{args.port}（令牌{'已' if _token else '未'}启用）", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("已停止", flush=True)
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
