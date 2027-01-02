import json
import os
import sys
import threading
import unittest
import urllib.error
import urllib.request
import uuid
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

    def test_extract_innertube_bootstrap_prefers_all_messages_and_fallback(self) -> None:
        # 1. 有 sortFilterSubMenuRenderer 时优先选择第 2 项 Live chat / All messages，而非 Top chat
        initial_data_with_menu = {
            "contents": {
                "twoColumnWatchNextResults": {
                    "conversationBar": {
                        "liveChatRenderer": {
                            "header": {
                                "liveChatHeaderRenderer": {
                                    "viewSelector": {
                                        "sortFilterSubMenuRenderer": {
                                            "subMenuItems": [
                                                {
                                                    "title": "Top chat",
                                                    "continuation": {
                                                        "reloadContinuationData": {"continuation": "cont_top_only"}
                                                    },
                                                },
                                                {
                                                    "title": "Live chat",
                                                    "continuation": {
                                                        "reloadContinuationData": {"continuation": "cont_all_messages"}
                                                    },
                                                },
                                            ]
                                        }
                                    }
                                }
                            },
                            "continuations": [
                                {"reloadContinuationData": {"continuation": "cont_default_top"}}
                            ],
                        }
                    }
                }
            }
        }
        fake_key_1 = f"unit-{uuid.uuid4().hex[:12]}"
        html_menu = (
            f'<html><script>ytcfg.set({{"INNERTUBE_API_KEY":"{fake_key_1}",'
            '"INNERTUBE_CLIENT_VERSION":"2.20261231.01.00"});</script>'
            f'<script>var ytInitialData = {json.dumps(initial_data_with_menu)};</script></html>'
        )
        api_key, client_ver, cont = bridge.extract_innertube_bootstrap(html_menu)
        self.assertEqual(api_key, fake_key_1)
        self.assertEqual(client_ver, "2.20261231.01.00")
        self.assertEqual(cont, "cont_all_messages")

        # 2. 无 subMenuItems 且无 CLIENT_VERSION 时回退到 continuations[0] 与默认版本
        initial_data_fallback = {
            "contents": {
                "twoColumnWatchNextResults": {
                    "conversationBar": {
                        "liveChatRenderer": {
                            "continuations": [
                                {"reloadContinuationData": {"continuation": "cont_fallback_only"}}
                            ]
                        }
                    }
                }
            }
        }
        fake_key_2 = f"unit-{uuid.uuid4().hex[:12]}"
        html_fallback = (
            f'<html><script>{{"INNERTUBE_API_KEY":"{fake_key_2}"}}</script>'
            f"<script>window['ytInitialData'] = {json.dumps(initial_data_fallback)};</script></html>"
        )
        api_key2, client_ver2, cont2 = bridge.extract_innertube_bootstrap(html_fallback)
        self.assertEqual(api_key2, fake_key_2)
        self.assertEqual(client_ver2, bridge.DEFAULT_INNERTUBE_CLIENT_VERSION)
        self.assertEqual(cont2, "cont_fallback_only")

        # 3. 缺 API Key 或缺 continuation 必须抛 RuntimeError
        fake_key_3 = f"unit-{uuid.uuid4().hex[:10]}"
        with self.assertRaises(RuntimeError):
            bridge.extract_innertube_bootstrap("<html>no key here</html>")
        with self.assertRaises(RuntimeError):
            bridge.extract_innertube_bootstrap(f'<html>"INNERTUBE_API_KEY":"{fake_key_3}"</html>')

    def test_innertube_parse_text_messages_and_badges(self) -> None:
        actions = [
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-1",
                            "authorExternalChannelId": "UCviewer1",
                            "authorName": {"simpleText": "阿明"},
                            "message": {"runs": [{"text": "#投票 怪兽"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-emoji",
                            "authorExternalChannelId": "UCviewerEmoji",
                            "authorName": {"simpleText": "表情观众"},
                            "message": {
                                "runs": [
                                    {"text": "加油 "},
                                    {"emoji": {"shortcuts": [":fire:"], "emojiId": "🔥"}},
                                ]
                            },
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-2",
                            "authorExternalChannelId": "UCviewer2",
                            "authorName": {"simpleText": "小美"},
                            "message": {"runs": [{"text": "#活"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-3",
                            "authorExternalChannelId": "UCviewer3",
                            "authorName": {"simpleText": "阿伟"},
                            "message": {"runs": [{"text": "#看 林医生"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-owner",
                            "authorExternalChannelId": "UCowner",
                            "authorName": {"simpleText": "房主"},
                            "authorBadges": [
                                {"liveChatAuthorBadgeRenderer": {"icon": {"iconType": "OWNER"}}}
                            ],
                            "message": {"runs": [{"text": "!next kaiju"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-mod",
                            "authorExternalChannelId": "UCmod",
                            "authorName": {"simpleText": "房管"},
                            "authorBadges": [
                                {"liveChatAuthorBadgeRenderer": {"icon": {"iconType": "MODERATOR"}}}
                            ],
                            "message": {"runs": [{"text": "!cam 停机坪"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatTextMessageRenderer": {
                            "id": "it-mod-say",
                            "authorExternalChannelId": "UCmod",
                            "authorName": {"simpleText": "房管"},
                            "authorBadges": [
                                {"liveChatAuthorBadgeRenderer": {"icon": {"iconType": "MODERATOR"}}}
                            ],
                            "message": {"runs": [{"text": "!say 请大家保持秩序"}]},
                        }
                    }
                }
            },
        ]
        msgs = bridge.parse_innertube_actions(actions)
        self.assertEqual(len(msgs), 7)
        self.assertEqual(msgs[0].text, "#投票 怪兽")
        self.assertFalse(msgs[0].is_owner or msgs[0].is_moderator)
        self.assertEqual(msgs[1].text, "加油 :fire:")
        self.assertEqual(msgs[2].text, "#活")
        self.assertEqual(msgs[3].text, "#看 林医生")
        self.assertTrue(msgs[4].is_owner)
        self.assertFalse(msgs[4].is_moderator)
        self.assertTrue(msgs[5].is_moderator)
        self.assertFalse(msgs[5].is_owner)

        for msg in msgs:
            res = self.router.handle_message(msg)
            if msg.message_id == "it-emoji":
                self.assertFalse(res["handled"])
                self.assertEqual(res["reason"], "not_a_command")
            else:
                self.assertTrue(res["handled"], f"Expected handled for {msg.message_id}: {res}")
        self.assertEqual(self.router.stats["l0_forwarded"], 3)
        self.assertEqual(self.router.stats["admin_forwarded"], 3)

    def test_innertube_parse_paid_messages_currencies(self) -> None:
        cases = [
            ("$5.00", 5.0, "USD"),
            ("US$25.00", 25.0, "USD"),
            ("NT$150.00", 150.0, "TWD"),
            ("¥50", 50.0, "JPY"),
            ("CN¥50", 50.0, "CNY"),
            ("A$10.00", 10.0, "AUD"),
            ("CA$10.00", 10.0, "CAD"),
            ("HK$20.00", 20.0, "HKD"),
            ("€12.50", 12.5, "EUR"),
            ("£8.00", 8.0, "GBP"),
            ("₩5,000", 5000.0, "KRW"),
            ("SGD 15.00", 15.0, "SGD"),
            ("MX$100.00", 100.0, "MX$"),
        ]
        for raw, expected_amt, expected_cur in cases:
            amt, cur = bridge.parse_purchase_amount(raw)
            self.assertAlmostEqual(amt, expected_amt, places=4, msg=f"raw={raw}")
            self.assertEqual(cur, expected_cur, msg=f"raw={raw}")
        # 未知币种绝不能误判成 USD
        self.assertEqual(bridge.estimate_usd(100.0, "MX$"), 0.0)
        # 裸 ¥50 按 JPY 折算（~0.335 USD），不会误夸大成 CNY 7 USD 空投档
        self.assertEqual(bridge.classify_super_chat_tier(50.0, "JPY"), "anonymous_tip_note")

        actions = [
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatPaidMessageRenderer": {
                            "id": "sc-it-1",
                            "authorExternalChannelId": "UCrich1",
                            "authorName": {"simpleText": "金主"},
                            "purchaseAmountText": {"simpleText": "NT$150.00"},
                            "message": {"runs": [{"text": "加油空投"}]},
                        }
                    }
                }
            },
            {
                "addChatItemAction": {
                    "item": {
                        "liveChatPaidStickerRenderer": {
                            "id": "st-it-1",
                            "authorExternalChannelId": "UCrich2",
                            "authorName": {"simpleText": "贴纸观众"},
                            "purchaseAmountText": {"simpleText": "A$10.00"},
                            "sticker": {"accessibility": {"accessibilityData": {"label": "加油贴纸"}}},
                        }
                    }
                }
            },
        ]
        msgs = bridge.parse_innertube_actions(actions)
        self.assertEqual(len(msgs), 2)
        self.assertTrue(msgs[0].is_super_chat)
        self.assertFalse(msgs[0].is_super_sticker)
        self.assertAlmostEqual(msgs[0].amount_value, 150.0)
        self.assertEqual(msgs[0].currency, "TWD")
        self.assertTrue(msgs[1].is_super_sticker)
        self.assertFalse(msgs[1].is_super_chat)
        self.assertAlmostEqual(msgs[1].amount_value, 10.0)
        self.assertEqual(msgs[1].currency, "AUD")
        self.assertEqual(msgs[1].text, "加油贴纸")

    def test_innertube_skips_initial_backlog_then_emits_live(self) -> None:
        fake_key = f"unit-{uuid.uuid4().hex[:12]}"
        watch_html = (
            f'<html><script>{{"INNERTUBE_API_KEY":"{fake_key}","INNERTUBE_CLIENT_VERSION":"2.20260102.00.00"}}</script>'
            '<script>var ytInitialData = {"liveChatRenderer":{"continuations":['
            '{"reloadContinuationData":{"continuation":"cont_0"}}]}};</script></html>'
        )
        seen_posts: List[Tuple[str, Dict[str, Any]]] = []
        responses = [
            # Poll 1：历史回放包含危险 !next，必须被跳过且推进 continuation
            {
                "continuationContents": {
                    "liveChatContinuation": {
                        "continuations": [
                            {"timedContinuationData": {"continuation": "cont_1", "timeoutMs": 3500}}
                        ],
                        "actions": [
                            {
                                "addChatItemAction": {
                                    "item": {
                                        "liveChatTextMessageRenderer": {
                                            "id": "hist-1",
                                            "authorExternalChannelId": "UCowner",
                                            "authorName": {"simpleText": "房主"},
                                            "authorBadges": [
                                                {"liveChatAuthorBadgeRenderer": {"icon": {"iconType": "OWNER"}}}
                                            ],
                                            "message": {"runs": [{"text": "!next kaiju"}]},
                                        }
                                    }
                                }
                            }
                        ],
                    }
                }
            },
            # Poll 2：实时消息必须正常输出，且低 timeoutMs 被钳制到 1.5s
            {
                "continuationContents": {
                    "liveChatContinuation": {
                        "continuations": [
                            {"invalidationContinuationData": {"continuation": "cont_2", "timeoutMs": 200}}
                        ],
                        "actions": [
                            {
                                "addChatItemAction": {
                                    "item": {
                                        "liveChatTextMessageRenderer": {
                                            "id": "live-1",
                                            "authorExternalChannelId": "UClive",
                                            "authorName": {"simpleText": "新观众"},
                                            "message": {"runs": [{"text": "#vote natural"}]},
                                        }
                                    }
                                }
                            }
                        ],
                    }
                }
            },
            # Poll 3：超大 timeoutMs 被钳制到 10.0s
            {
                "continuationContents": {
                    "liveChatContinuation": {
                        "continuations": [
                            {"reloadContinuationData": {"continuation": "cont_3", "timeoutMs": 60000}}
                        ],
                        "actions": [],
                    }
                }
            },
        ]

        def fake_get(url: str, headers: Dict[str, str], timeout_sec: float) -> str:
            self.assertIn("https://www.youtube.com/live_chat?is_popout=1&v=", url)
            self.assertIn("cUYmd_dS0BA", url)
            self.assertIn("User-Agent", headers)
            self.assertEqual(headers.get("Accept-Language"), "zh-CN,en;q=0.9")
            self.assertEqual(timeout_sec, 10.0)
            return watch_html

        def fake_post(url: str, body: bytes, headers: Dict[str, str], timeout_sec: float) -> Dict[str, Any]:
            self.assertIn(f"key={fake_key}", url)
            parsed = json.loads(body.decode("utf-8"))
            seen_posts.append((url, parsed))
            return responses[len(seen_posts) - 1]

        reader = bridge.InnertubeLiveChatReader("cUYmd_dS0BA", http_get=fake_get, http_post=fake_post)
        self.assertTrue(reader.is_alive())

        batch1 = reader.get()
        self.assertEqual(batch1, [])
        self.assertEqual(seen_posts[0][1]["continuation"], "cont_0")
        self.assertAlmostEqual(reader.poll_interval_sec, 3.5)
        self.assertTrue(reader.is_alive())

        batch2 = reader.get()
        self.assertEqual(len(batch2), 1)
        self.assertEqual(batch2[0].message_id, "live-1")
        self.assertEqual(batch2[0].text, "#vote natural")
        self.assertEqual(seen_posts[1][1]["continuation"], "cont_1")
        self.assertAlmostEqual(reader.poll_interval_sec, 1.5)

        batch3 = reader.get()
        self.assertEqual(batch3, [])
        self.assertEqual(seen_posts[2][1]["continuation"], "cont_2")
        self.assertAlmostEqual(reader.poll_interval_sec, 10.0)

        # 验证经 run_chat_pump_loop 完整串联时遵循 poll_interval_sec 且历史消息不转发
        self.cfg.yt_video_id = "cUYmd_dS0BA"
        waited: List[float] = []

        class RecordingStopEvent:
            def __init__(self) -> None:
                self._set = False

            def is_set(self) -> bool:
                return self._set

            def wait(self, timeout: float = 0.0) -> bool:
                waited.append(timeout)
                if len(waited) >= 2:
                    self._set = True
                return self._set

        pump_idx = 0

        def pump_post(url: str, body: bytes, headers: Dict[str, str], timeout_sec: float) -> Dict[str, Any]:
            nonlocal pump_idx
            resp = responses[pump_idx]
            pump_idx += 1
            return resp

        bridge.run_chat_pump_loop(
            self.router,
            RecordingStopEvent(),  # type: ignore[arg-type]
            reader_factory=lambda vid: bridge.InnertubeLiveChatReader(vid, http_get=fake_get, http_post=pump_post),
        )
        self.assertEqual(waited, [3.5, 1.5])
        self.assertEqual(self.router.stats["admin_forwarded"], 0)
        self.assertEqual(self.router.stats["l0_forwarded"], 1)

    def test_innertube_missing_continuation_stops_alive(self) -> None:
        fake_key = f"unit-{uuid.uuid4().hex[:12]}"
        watch_html = (
            f'<html><script>{{"INNERTUBE_API_KEY":"{fake_key}"}}</script>'
            '<script>var ytInitialData = {"liveChatRenderer":{"continuations":['
            '{"reloadContinuationData":{"continuation":"cont_0"}}]}};</script></html>'
        )
        requested_urls: List[str] = []

        def fake_popout_get(u: str, h: Dict[str, str], t: float) -> str:
            requested_urls.append(u)
            return watch_html

        reader = bridge.InnertubeLiveChatReader(
            "cUYmd_dS0BA",
            http_get=fake_popout_get,
            http_post=lambda u, b, h, t: {"continuationContents": {"liveChatContinuation": {"actions": []}}},
        )
        self.assertEqual(requested_urls, ["https://www.youtube.com/live_chat?is_popout=1&v=cUYmd_dS0BA"])
        self.assertTrue(reader.is_alive())
        self.assertEqual(reader.get(), [])
        self.assertFalse(reader.is_alive())

        # 若响应直接缺少 liveChatContinuation 同样置 False，且 terminate() 安全幂等
        reader2 = bridge.InnertubeLiveChatReader(
            "cUYmd_dS0BA",
            http_get=lambda u, h, t: watch_html,
            http_post=lambda u, b, h, t: {},
        )
        self.assertEqual(reader2.get(), [])
        self.assertFalse(reader2.is_alive())
        reader2.terminate()
        self.assertFalse(reader2.is_alive())


if __name__ == "__main__":
    unittest.main()
