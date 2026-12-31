# 3D AI Disaster Sandbox · 商用与 24×7 直播资产授权台账

> **合规红线**：任何在公开直播间、商业化打赏或短视频切片中展示的 3D 模型、贴图、字体、音效与代码，必须具备清晰的商用与二次分发/公开播放授权。若某项授权存疑，必须立即停用并替换。

| 资产类别 | 资产名称 / 来源 | 所在路径 / 使用方式 | 授权协议 | 允许商用直播 / 切片 | 允许修改 / 随包分发 | 风险等级 | 备注与替代措施 |
| :--- | :--- | :--- | :--- | :---: | :---: | :---: | :--- |
| **3D 人物/载具/建筑/道路** | Kenney（Mini Characters 1 / Car Kit / City Kit Commercial / City Kit Suburban / City Kit Roads） | `Engine.Presentation/Assets/Models/{Characters,Cars,CityCommercial,CitySuburban,Roads}/`（~7.1 MB） | **CC0 1.0 Public Domain** | ✅ 允许 | ✅ 允许（无需强制署名，已于 README 致谢） | 🟢 无风险 | 可直接商用直播、录屏、打包分发 |
| **3D 怪兽模型** | Quaternius Ultimate Monsters (`Big/Dino.gltf`, `Big/Yeti.gltf`, `Flying/Dragon_Evolved.gltf`, `Flying/Squidle.gltf`, `Flying/Armabee_Evolved.gltf`, `Flying/Armabee.gltf`, `Atlas_Monsters.png`) | `Engine.Presentation/Assets/Models/Kaiju/`（~5.8 MB） | **CC0 1.0 Public Domain** | ✅ 允许 | ✅ 允许 | 🟢 无风险 | 建议在下载原包归档一份原始 License 截图留证 |
| **程序化网格与着色器** | 地质剖面、树脂海湾、影棚底板、弹坑/碎石、门头招牌、防雾浮牌、天候粒子 | `Engine.Presentation/Shaders/` 与 `Scripts/`（项目自研） | **MIT（本项目）** | ✅ 允许 | ✅ 允许 | 🟢 无风险 | 完全原创 |
| **Linux 容器中文字体** | `Noto Sans CJK`（`fonts-noto-cjk` 系统包） | `live-docker/Dockerfile` Apt 安装 | **SIL Open Font License 1.1** | ✅ 允许 | ✅ 允许（按 OFL 保留版权声明即可） | 🟢 无风险 | 严禁将 Windows `msyh.ttc` / 微软雅黑随 Docker 镜像分发（避免字体版权风险） |
| **Windows 桌面运行字体** | 用户本地系统字体回退 | Windows 客户端本机调用 | 本机 OS 授权 | ⚠️ 仅本机渲染 | ❌ 禁止随包分发 | 🟡 中（若直接导出打包） | Windows 商业发行包建议内嵌 **Noto Sans SC (SIL OFL 1.1)** 或 **HarmonyOS Sans / 思源黑体**，彻底规避字体纠纷 |
| **核心引擎与框架** | Godot Engine 4.x (.NET) / .NET 8/10 / xUnit | 运行与构建依赖 | **MIT** | ✅ 允许 | ✅ 允许 | 🟢 无风险 | 遵守 MIT 版权声明 |
| **环境底噪与事件音效** | 已内置 19 个 **CC0 1.0** 标准化 Ogg Vorbis 音频（`44100 Hz` 双声道，共 ~8.41 MB；含 5 大场景自适应白噪音、三段式柔和→紧迫→灾爆 BGM、载具/直升机/胜负音效；来源见下方音频明细表） | `Assets/Audio/`、发布包 `DisasterSandbox_Release/Assets/Audio/`、`live-docker/data/audio/`（挂 `/app/Assets/Audio:ro`） | **CC0 1.0 Public Domain** | ✅ 允许 | ✅ 允许 | 🟢 无风险 | 原始文件暂存 `raw_audio/`（已入 `.gitignore`），可随时用 `scripts/process_cc0_audio.py` 重编码 |
| **LLM 推理输出文本** | NVIDIA NIM / OpenAI 兼容 / 本地模型 | 运行期实时生成台词与决策 | 各供应商商用 API 条款 | ⚠️ 需合规过滤 | — | 🟡 需持续治理 | 上线前必须核对对应 API 服务商对公开直播展示的条款，且强制经 `BroadcastContentGuard` 全量敏感词拦截 |

## CC0 1.0 音频资产明细台账（`2026-12-31` 已入库并核验）

> 全部经 `ffmpeg 8.0` 标准化为 `44100 Hz` / 双声道 / `libvorbis` (`.ogg`)，并经 `ffprobe` 校验解码正常；`ambient_city.ogg` 与双阶段 BGM 在 `BroadcastAudioManager.cs` 中已启用 `Loop = true` 无缝循环。

| 本地路径（主目录） | 实际来源 URL（详情页 / 预览流） | 作者 | 许可 | 下载日期 | 时长 | 大小 | 目标 LUFS | SHA-256 |
| :--- | :--- | :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| `Assets/Audio/ambient_city.ogg` | `https://freesound.org/people/OutofPhaze/sounds/463901/`<br>(`https://cdn.freesound.org/previews/463/463901_8044044-hq.mp3`) | `OutofPhaze` | CC0 1.0 | 2026-12-31 | 32.00s | 568,821 B | -28.0 LUFS | `C5BD353598926DA33AE98531079CBF6CEE6E7079A9317855DD0843FBF8B87444` |
| `Assets/Audio/ambient_coast.ogg` | `https://freesound.org/people/amholma/sounds/376795/`<br>(`https://cdn.freesound.org/previews/376/376795_6128004-hq.mp3`) | `amholma` | CC0 1.0 | 2026-12-31 | 32.00s | 462,449 B | -31.0 LUFS | `CE43452274D953EE845579C915D536DF9578A00C9FE9D1EF7FF28474EC18B836` |
| `Assets/Audio/ambient_mountain.ogg` | `https://freesound.org/people/greysound/sounds/547923/`<br>(`https://cdn.freesound.org/previews/547/547923_189568-hq.mp3`) | `greysound` | CC0 1.0 | 2026-12-31 | 32.00s | 466,962 B | -31.0 LUFS | `257CD682EC8A5E63F5F36974713EE28A1FF8DC07C1413339C4408848F372A43E` |
| `Assets/Audio/ambient_indoor.ogg` | `https://freesound.org/people/kyles/sounds/635727/`<br>(`https://cdn.freesound.org/previews/635/635727_612689-hq.mp3`) | `kyles` | CC0 1.0 | 2026-12-31 | 32.00s | 445,449 B | -33.0 LUFS | `A2BA2CDAFA28272E210A2CF1ED5502A7B3221C6E2791A72C1E054018D34DE1D0` |
| `Assets/Audio/ambient_disaster.ogg` | `https://freesound.org/people/RyanKingArt/sounds/717579/`<br>(`https://cdn.freesound.org/previews/717/717579_11069322-hq.mp3`) | `RyanKingArt` | CC0 1.0 | 2026-12-31 | 32.00s | 272,613 B | -30.5 LUFS | `E93C7BD6D07BB8C4EE3A2BB75FCE6CE3E1119F2C8D2174D56D91D75DA2655369` |
| `Assets/Audio/alarm.ogg` | `https://freesound.org/people/Qvantor/sounds/882931/`<br>(`https://cdn.freesound.org/previews/882/882931_19512113-hq.mp3`) | `Qvantor` | CC0 1.0 | 2026-12-31 | 4.00s | 68,800 B | -16.0 LUFS | `CF2F22964CC24E53EDA18FEC0DF2D2E543A8B5741F47B61050A7DB76B37D0A4B` |
| `Assets/Audio/onset_impact.ogg` | `https://freesound.org/s/535557/`<br>(`https://cdn.freesound.org/previews/535/535557_9015615-hq.mp3`) | `XHALE303` | CC0 1.0 | 2026-12-31 | 2.39s | 53,617 B | -14.0 LUFS | `002586BE5D2E40D1C58BEE4936B139AE754039983C28727AB66161A9C6863792` |
| `Assets/Audio/kaiju_roar.ogg` | `https://freesound.org/people/icyjim/sounds/476083/`<br>(`https://cdn.freesound.org/previews/476/476083_5626564-hq.mp3`) | `icyjim` | CC0 1.0 | 2026-12-31 | 4.50s | 71,616 B | -14.0 LUFS | `F8A61182D2C5F3EA8236CA84BF6F4E2D66884D746BF28F0834E846643EC42514` |
| `Assets/Audio/clue_cleared.ogg` | `https://freesound.org/people/Qvantor/sounds/878611/`<br>(`https://cdn.freesound.org/previews/878/878611_19512113-hq.mp3`) | `Qvantor` | CC0 1.0 | 2026-12-31 | 2.00s | 39,518 B | -18.0 LUFS | `81DFE1139699B073609DADEAB5921CE73B88591173D58CE3E2B03F10C1FC66F6` |
| `Assets/Audio/victory_cheer.ogg` | `https://freesound.org/s/456966/`<br>(`https://cdn.freesound.org/previews/456/456966_6456158-hq.mp3`) | `FunWithSound` | CC0 1.0 | 2026-12-31 | 4.50s | 83,782 B | -16.0 LUFS | `CAFB2E3AF2511129F0D41B3FF9289B3CD5935CFC027F04A940C8439E2B9655D2` |
| `Assets/Audio/bgm_calm_loop.ogg` | `https://opengameart.org/content/meadow-thoughts`<br>(`https://opengameart.org/sites/default/files/Meadow%20Thoughts.ogg`) | `Écrivain` | CC0 1.0 | 2026-12-31 | 149.80s | 1,546,648 B | -26.5 LUFS | `9A21D7637C57131ABC9B33C3D4F0A8C2B68A9852F80E68CD8200A1A47F3FDE66` |
| `Assets/Audio/bgm_tension_loop.ogg` | `https://opengameart.org/content/insistent-background-loop`<br>(`https://opengameart.org/sites/default/files/Insistent_0.ogg`) | `yd` | CC0 1.0 | 2026-12-31 | 128.70s | 1,748,882 B | -26.0 LUFS | `96CBF8D9D385E4F62F71949DAB09B0D69FC855024C422434F0021E45FA8998BC` |
| `Assets/Audio/bgm_calamity_loop.ogg` | `https://opengameart.org/content/determined-pursuit-epic-orchestra-loop`<br>(`https://opengameart.org/sites/default/files/determined_pursuit_loop.wav`) | `Emma_MA` | CC0 1.0 | 2026-12-31 | 108.00s | 2,201,926 B | -24.0 LUFS | `AA6EB3F4706F59D9C3E00D151CEEA666EFDB18856873B078D58514A7C7D3E29B` |
| `Assets/Audio/heli_takeoff.ogg` | `https://freesound.org/people/peridactyloptrix/sounds/188820/`<br>(`https://cdn.freesound.org/previews/188/188820_2737063-hq.mp3`) | `peridactyloptrix` | CC0 1.0 | 2026-12-31 | 9.50s | 124,917 B | -16.0 LUFS | `413C24F80CFF2F45068B0AE46DFA425154C0832976008A0BE45C48CFDCD36057` |
| `Assets/Audio/veh_car_loop.ogg` | `https://freesound.org/people/MickBoere/sounds/348857/`<br>(`https://cdn.freesound.org/previews/348/348857_3411936-hq.mp3`) | `MickBoere` | CC0 1.0 | 2026-12-31 | 1.82s | 34,935 B | -22.0 LUFS | `CF8B223C79D7C13EAB9CACC9C70A378A982C89EC3236C615F0E774F72AC24344` |
| `Assets/Audio/veh_suv_loop.ogg` | `https://freesound.org/people/kyles/sounds/451929/`<br>(`https://cdn.freesound.org/previews/451/451929_612689-hq.mp3`) | `kyles` | CC0 1.0 | 2026-12-31 | 10.80s | 190,607 B | -22.0 LUFS | `18DA94E3B614F91F9598B75E63F164A1E2E6C41B0EFC0E0B4A478B9F6926782F` |
| `Assets/Audio/veh_van_loop.ogg` | `https://freesound.org/people/kyles/sounds/637516/`<br>(`https://cdn.freesound.org/previews/637/637516_612689-hq.mp3`) | `kyles` | CC0 1.0 | 2026-12-31 | 10.80s | 165,620 B | -22.0 LUFS | `C2B53F6B08590A0FA13E34E550EECDB59838ED8CE201CC1F7C4C0AFC39FF0B43` |
| `Assets/Audio/veh_emergency_loop.ogg` | `https://freesound.org/people/sapperlapje/sounds/819369/`<br>(`https://cdn.freesound.org/previews/819/819369_1962855-hq.mp3`) | `sapperlapje` | CC0 1.0 | 2026-12-31 | 11.00s | 176,387 B | -19.0 LUFS | `586CA6026ABFAAF9FBDCD2743CCA4215DD8CA34A609108D3AA4FDEDCD0EA24CA` |
| `Assets/Audio/defeat_sting.ogg` | `https://freesound.org/people/HarDuKK/sounds/412053/`<br>(`https://cdn.freesound.org/previews/412/412053_3730202-hq.mp3`) | `HarDuKK` | CC0 1.0 | 2026-12-31 | 5.00s | 90,041 B | -16.0 LUFS | `413E6A4FE879D35356D812625042145BD1DE544E00D56EC58E193FD648E700EE` |

> 同步状态：以上 **19 个** `.ogg` 文件已同步复制至 `DisasterSandbox_Release/Assets/Audio/` 与 `live-docker/data/audio/`；`alert_ping` 为可选独立提示音槽位，本次未下载（代码缺文件自动静默降级）。

## 审查行动清单（Phase 0 退出前确认）
- [ ] 在私有归档中留存 Kenney 与 Quaternius CC0 页面快照与下载来源链接。
- [ ] 正式对外分发 Windows 单机商业包前，内嵌 `Noto Sans SC`（OFL 1.1）替换对系统默认字体的隐性依赖。
- [x] 已完成全部 19 个 CC0 1.0 音频素材（5 大场景自适应白噪音 + 三段式循环 BGM + 事件/载具/直升机/胜负音效）的下载、标准化转码、三目录同步与台账 SHA-256 登记。
