import json
import os
import sys
import threading
import unittest
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any, Dict, List, Tuple

BRIDGE_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if BRIDGE_DIR not in sys.path:
    sys.path.insert(0, BRIDGE_DIR)

import yt_chat_bridge as bridge  # noqa: E402


class MockGatewayServer:
    """本地离线 Mock LocalLiveEventGateway + Godot /health。"""

    def __init__(self, expected_token: str = "gw-secret"):
        self.expected_token = expected_token
        self.received: List[Tuple[str, Dict[str, Any], str]] = []
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, format: str, *args: Any) -> None:
                return

            def do_GET(self) -> None:  # noqa: N802
                if self.path == "/health":
                    data = json.dumps(
                        {"ok": True, "alive": 12, "agents": [{"id": 5, "name": "林医生"}]}
                    ).encode("utf-8")
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(data)))
                    self.end_headers()
                    self.wfile.write(data)
                    return
                self.send_response(404)
                self.end_headers()

            def do_POST(self) -> None:  # noqa: N802
                length = int(self.headers.get("Content-Length") or "0")
                raw = self.rfile.read(length) if length > 0 else b"{}"
                payload = json.loads(raw.decode("utf-8"))
                tok = self.headers.get("X-Live-Token") or ""
                if self.path in ("/api/v1/l1/event", "/api/v1/admin/command") and tok != outer.expected_token:
                    resp = json.dumps({"ok": False, "error": "unauthorized"}).encode("utf-8")
                    self.send_response(401)
                else:
                    outer.received.append((self.path, payload, tok))
                    resp = json.dumps({"ok": True, "queued": True}).encode("utf-8")
                    self.send_response(202)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(resp)))
                self.end_headers()
                self.wfile.write(resp)

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.server.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}"
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def start(self) -> None:
        self.thread.start()

    def stop(self) -> None:
        self.server.shutdown()
        self.server.server_close()


class TestYtChatBridge(unittest.TestCase):
    def setUp(self) -> None:
        self.mock_gw = MockGatewayServer(expected_token="gw-secret")
        self.mock_gw.start()
        self.clock = 1000.0
        self.cfg = bridge.BridgeConfig(
            live_gateway_url=self.mock_gw.url,
            live_gateway_token="gw-secret",
            godot_health_url=f"{self.mock_gw.url}/health",
            admin_console_bind="127.0.0.1",
            admin_console_port=0,
            admin_console_token="console-secret-token",
            enable_l1_paid_events=False,
            chat_user_cooldown_sec=30.0,
            chat_global_rate_limit_per_10s=20,
        )
        self.gw_client = bridge.GatewayClient(
            self.cfg.live_gateway_url,
            token=self.cfg.live_gateway_token,
            godot_health_url=self.cfg.godot_health_url,
        )
        self.router = bridge.BridgeRouter(self.cfg, self.gw_client, now_provider=lambda: self.clock)

    def tearDown(self) -> None:
        self.mock_gw.stop()

    def test_l0_parsing_cooldown_and_idempotency(self) -> None:
        # 中文投票简写
        r1 = self.router.handle_message(
            bridge.ChatMessage("m1", "u1", "阿明", "#投票 怪兽")
        )
        self.assertTrue(r1["handled"])
        self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/l0/vote")
        self.assertEqual(self.mock_gw.received[-1][1]["option"], "kaiju")

        # 重复 message_id 幂等去重
        r_dup = self.router.handle_message(
            bridge.ChatMessage("m1", "u1", "阿明", "#投票 自然")
        )
        self.assertFalse(r_dup["handled"])
        self.assertEqual(r_dup["reason"], "duplicate")

        # 同用户 30s 冷却拦截
        self.clock += 5.0
        r_cd = self.router.handle_message(
            bridge.ChatMessage("m2", "u1", "阿明", "#vote natural")
        )
        self.assertFalse(r_cd["handled"])
        self.assertEqual(r_cd["reason"], "user_cooldown")

        # 冷却结束后英文预测与 #看 聚焦
        self.clock += 31.0
        r_pred = self.router.handle_message(
            bridge.ChatMessage("m3", "u1", "阿明", "#predict survivor:5")
        )
        self.assertTrue(r_pred["handled"])
        self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/l0/predict")
        self.assertEqual(self.mock_gw.received[-1][1]["targetNpcId"], 5)

        r_focus = self.router.handle_message(
            bridge.ChatMessage("m4", "u2", "小红", "#看 林医生\x00\u202e")
        )
        self.assertTrue(r_focus["handled"])
        self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/l0/focus")
        self.assertEqual(self.mock_gw.received[-1][1]["targetName"], "林医生")

    def test_l1_super_chat_tiers_and_disabled_gate(self) -> None:
        # 总开关关闭时必须拦截
        blocked = self.router.handle_message(
            bridge.ChatMessage("sc0", "u9", "土豪", "加油", is_super_chat=True, amount_value=50, currency="USD")
        )
        self.assertFalse(blocked["handled"])
        self.assertEqual(blocked["reason"], "l1_disabled")
        self.assertEqual(len(self.mock_gw.received), 0)

        # 打开 L1 后校验 3 档映射与目标 NPC 自动解析
        self.cfg.enable_l1_paid_events = True
        low = self.router.handle_message(
            bridge.ChatMessage("sc1", "u10", "观众甲", "去医院看看", is_super_chat=True, amount_value=2, currency="USD")
        )
        self.assertTrue(low["handled"])
        self.assertEqual(low["eventType"], "anonymous_tip_note")
        self.assertEqual(self.mock_gw.received[-1][1]["targetNpcId"], 5)

        mid = self.router.handle_message(
            bridge.ChatMessage("sc2", "u11", "观众乙", "空投补给", is_super_chat=True, amount_value=10, currency="USD")
        )
        self.assertTrue(mid["handled"])
        self.assertEqual(mid["eventType"], "supply_airdrop")

        high = self.router.handle_message(
            bridge.ChatMessage("sc3", "u12", "观众丙", "断电危机", is_super_chat=True, amount_value=25, currency="USD")
        )
        self.assertTrue(high["handled"])
        self.assertEqual(high["eventType"], "localized_blackout")
        self.assertEqual(self.mock_gw.received[-1][2], "gw-secret")

        # 未知币种保守落最低档，绝不夸大金额
        self.assertEqual(bridge.classify_super_chat_tier(99999, "ZZZ"), "anonymous_tip_note")

    def test_admin_commands_authorization(self) -> None:
        # 普通观众发 ! 指令一律静默丢弃
        normal = self.router.handle_message(
            bridge.ChatMessage("a1", "u1", "路人", "!next kaiju", is_owner=False, is_moderator=False)
        )
        self.assertFalse(normal["handled"])
        self.assertEqual(normal["reason"], "unauthorized_admin")
        self.assertEqual(self.router.stats["dropped_unauthorized_admin"], 1)

        # 房管与房主放行并转发至 /api/v1/admin/command
        mod = self.router.handle_message(
            bridge.ChatMessage("a2", "u2", "房管", "!cam 停机坪", is_moderator=True)
        )
        self.assertTrue(mod["handled"])
        self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/admin/command")
        self.assertEqual(self.mock_gw.received[-1][1]["value"], "helipad")

        owner = self.router.handle_message(
            bridge.ChatMessage("a3", "u3", "房主", "!say 欢迎收看今晚直播", is_owner=True)
        )
        self.assertTrue(owner["handled"])
        self.assertEqual(self.mock_gw.received[-1][1]["action"], "say")

    def test_web_console_auth_and_no_secret_leak(self) -> None:
        # 非回环地址且无 Token 必须 fail-closed 拒绝启动
        bad_cfg = bridge.BridgeConfig(admin_console_bind="0.0.0.0", admin_console_token="")
        with self.assertRaises(ValueError):
            bad_cfg.validate_security()

        # 注入伪造环境变量敏感信息，验证 /api/status 绝不泄露
        old_key = os.environ.get("LLM_CLOUD_API_KEYS")
        old_rtmp = os.environ.get("RTMP_URL")
        os.environ["LLM_CLOUD_API_KEYS"] = "sk-do-not-leak-1234567890"
        os.environ["RTMP_URL"] = "rtmp://secret.example/live/streamkey-xyz"
        server = bridge.build_http_server(self.router)
        port = server.server_address[1]
        t = threading.Thread(target=server.serve_forever, daemon=True)
        t.start()
        try:
            # 1. GET / 返回单页 HTML 且不含 Token
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/", timeout=2.0) as resp:
                html = resp.read().decode("utf-8")
                self.assertEqual(resp.status, 200)
                self.assertNotIn("console-secret-token", html)

            # 2. 无 Token -> 401
            with self.assertRaises(urllib.error.HTTPError) as ctx_no:
                urllib.request.urlopen(f"http://127.0.0.1:{port}/api/status", timeout=2.0)
            self.assertEqual(ctx_no.exception.code, 401)

            # 3. 错 Token -> 401
            bad_req = urllib.request.Request(
                f"http://127.0.0.1:{port}/api/status",
                headers={"X-Admin-Token": "wrong-token"},
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx_bad:
                urllib.request.urlopen(bad_req, timeout=2.0)
            self.assertEqual(ctx_bad.exception.code, 401)

            # 4. 正确 Bearer Token -> 200 且严禁泄露密钥/RTMP/Token
            ok_req = urllib.request.Request(
                f"http://127.0.0.1:{port}/api/status",
                headers={"Authorization": "Bearer console-secret-token"},
            )
            with urllib.request.urlopen(ok_req, timeout=2.0) as resp:
                raw = resp.read().decode("utf-8")
                self.assertEqual(resp.status, 200)
                self.assertNotIn("sk-do-not-leak", raw)
                self.assertNotIn("streamkey-xyz", raw)
                self.assertNotIn("console-secret-token", raw)
                self.assertNotIn("gw-secret", raw)
                data = json.loads(raw)
                self.assertTrue(data["ok"])
                self.assertEqual(data["bridge_mode"], "admin-only")

            # 5. POST /api/action 完整转发
            act_req = urllib.request.Request(
                f"http://127.0.0.1:{port}/api/action",
                data=json.dumps({"action": "cam", "value": "overview"}).encode("utf-8"),
                headers={"Content-Type": "application/json", "X-Admin-Token": "console-secret-token"},
                method="POST",
            )
            with urllib.request.urlopen(act_req, timeout=2.0) as resp:
                self.assertEqual(resp.status, 202)
                self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/admin/command")
        finally:
            server.shutdown()
            server.server_close()
            if old_key is None:
                os.environ.pop("LLM_CLOUD_API_KEYS", None)
            else:
                os.environ["LLM_CLOUD_API_KEYS"] = old_key
            if old_rtmp is None:
                os.environ.pop("RTMP_URL", None)
            else:
                os.environ["RTMP_URL"] = old_rtmp

    def test_chat_pump_admin_only_and_mock_reader(self) -> None:
        # 1. 无 ID 时进入 admin-only 并干净等待退出
        stop1 = threading.Event()
        stop1.set()
        bridge.run_chat_pump_loop(self.router, stop1)
        self.assertEqual(self.router.bridge_mode, "admin-only")
        self.assertFalse(self.router.yt_connected)

        # 2. 注入 mock reader 完整走通采集 -> 路由 -> Mock Gateway
        self.cfg.yt_video_id = "dQw4w9WgXcQ"
        stop2 = threading.Event()

        class FakeBatch:
            def __init__(self, items: List[Any]):
                self._items = items

            def sync_items(self) -> List[Any]:
                return self._items

        class FakeReader:
            def __init__(self) -> None:
                self.calls = 0

            def is_alive(self) -> bool:
                return self.calls == 0

            def get(self) -> FakeBatch:
                self.calls += 1
                stop2.set()
                return FakeBatch([bridge.ChatMessage("mock-1", "u77", "测试观众", "#vote kaiju")])

            def terminate(self) -> None:
                return

        bridge.run_chat_pump_loop(self.router, stop2, reader_factory=lambda vid: FakeReader())
        self.assertEqual(self.mock_gw.received[-1][0], "/api/v1/l0/vote")
        self.assertEqual(self.mock_gw.received[-1][1]["option"], "kaiju")


if __name__ == "__main__":
    unittest.main()
