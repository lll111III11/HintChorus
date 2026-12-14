<!-- language tabs: keep this block at the very top so the README switcher is visible on GitHub -->
## 语言 / Languages

| 语言 | 入口 |
| --- | --- |
| **中文** | 本页 ｜ [完整中文文档](docs/zh/) |
| **English** | [README](docs/en/README.md) |
| **Français** | [README](docs/fr/README.md) |
| **Русский** | [README](docs/ru/README.md) |
| **Español** | [README](docs/es/README.md) |
| **多语言 / Multilingual**（22 种客户端语言 + 翻译文件） | [docs/languages.md](docs/languages.md) |

> **官网**：<https://37ljd8kpov0ck30769t.traesite.cn>（EN / 中文 / Русский）
> **无限期测试**：HintChorus 即将进入无限期测试期；官网与插件站为权威参考，GitHub 当前版本仍可下载。

---

# HintChorus

**SCP:SL 服务端 UI 虚拟层 · HC Virtual ID**

> 当前版本 **15.0.0.0（Beta）**：适配 SCP:SL **15.0.0 公共测试版**（LabAPI 2.0 / DisplayKit）。**15.0.0 正式版尚未发布，本版本仍在等待并跟进后续 15.0.0 正式版。**
>
> 本版新增 **HTML + CSS → 游戏内 DisplayKit 元素 UI**：对 `sailfar-ui-overrides.json` 中指定的插件（如 EXPAS）读取 HTML/CSS 模板并转换为 DisplayKit 元素渲染。

一句话：游戏只给所有插件**一条**提示通道，谁后发谁覆盖。HintChorus 把这一个通道变成**按调用方隔离的虚拟 UI 层**——插件照旧调用真实 API，实际上每次写入都进入 **HC Virtual ID** 队列，由主循环异步同步后合并渲染。

[![License: CC0-1.0](https://img.shields.io/badge/License-CC0--1.0-lightgrey.svg)](https://creativecommons.org/publicdomain/zero/1.0/)
![Platform](https://img.shields.io/badge/SCP%3ASL-LabAPI-blue)

## 架构：虚拟 UI 层（Virtual UI Layer）

HintChorus 不是“又一个 Hint 插件”，而是 UI 调用与渲染之间的一层虚拟机：

1. **调用方以为在调真实 UI**
   `player.SendHint` / `hub.hints.Show` / `SendBroadcast` / 控制台 / CASSIE / 管理端聊天 / 命中标记全部照旧调用，立即返回，不需要引用本插件。
2. **实际进入 HC Virtual ID**
   拦截层沿调用栈派生确定性 ID：`UUIDv5(表面 | 程序集 | 注册点 | [IL偏移])`。一个 ID 独占一个信口，重启后 ID 不变，可落盘、可起别名、可合并。
3. **异步同步**
   写入先进入 `VirtualUiQueue` 排队；主循环每 **40ms** 统一同步到各自信口，再由唯一写者合并渲染下发。调用方与渲染彻底解耦，同帧大量重发也不会在调用栈里互相顶掉。
4. **结果**
   多插件互不覆盖、位置稳定、每条内容各自到期；插件零改动。

> 命名：UiId 体系正式命名为 **HC Virtual ID**（代码入口 `HcVirtualId`）。
> 查询：`UiIsolation.VirtualIds` ｜ 控制台 `Hint vid [编号|sync]` ｜ 落盘 `configs/<端口>/HintChorus/uiids.yml`

## 覆盖的 UI 表面

| 表面 | 接管点 | 状态 |
| --- | --- | --- |
| 提示条 Hint | `HintDisplay.Show` / LabAPI `SendHint` | 已接管 |
| 屏幕广播 Broadcast | `Broadcast.TargetAddElement` / RPC | 已接管 |
| 玩家控制台 Console | `GameConsole.SendToClient` | 已接管 |
| CASSIE 播报 | `CassieAnnouncement` 入队 | 已接管 |
| 管理端聊天 AdminChat | `AdminChat` 发送 | 已接管 |
| 命中标记 HitMarker | 准星命中下发 | 已接管 |
| 设置页 SSS / 对讲机 | 注册、复写与显示 | 已接管 |

LabAPI 与 EXILED 两套写法都能吃下；覆盖情况可用 `UiIsolation.Surfaces` 与 `FrameworkCompat` 核对，盲区会显式标出。

## 安装

1. 把 `HintChorus.dll` 放进 `plugins/global/`
2. 启动服务器：首次自动释放 `0.dll`（永久 shim）、引导 payload 与依赖映射，并提示重启一次
3. 重启后由 `0.dll` 抢先安装拦截层；以后更新只替换 `HintChorus.dll`
4. 按需修改 `configs/<端口>/HintChorus/config.yml`（**键名 snake_case**，见 [默认配置](docs/default-config.yml)）

| 下载 | 链接 |
| --- | --- |
| 仓库内 DLL（Beta） | [`HintChorus.dll`](HintChorus.dll) |
| 发行页（推荐） | [最新发行](https://github.com/lll111III111/HintChorus/releases/latest) ｜ [全部发行](https://github.com/lll111III111/HintChorus/releases) |

## 常用命令（仅服务器后台终端）

| 命令 | 作用 |
| --- | --- |
| `Hint vid` | 列出全部 HC Virtual ID 与异步同步队列状态 |
| `Hint vid <编号>` | 单条虚拟 ID 明细（表面 / 插件 / 注册点 / 命中数） |
| `Hint vid sync` | 立即同步排队写入 |
| `Hint orvs` | 检测主流 Hint 插件并按编号回退，互不影响 |
| `Hint refresh` | 跳过 50ms 收集窗口，立即刷新一次 |
| `Hint lang [reload\|path]` | 查看 / 热重载语言包 |
| `Hc setup` / `Hc update` | 首次运行向导 / 立即检查更新 |

## 文档

| 文档 | 说明 |
| --- | --- |
| [docs/zh/](docs/zh/) | 中文完整文档（架构 / API / 排障） |
| [docs/en/](docs/en/README.md) · [docs/fr/](docs/fr/README.md) · [docs/ru/](docs/ru/README.md) · [docs/es/](docs/es/README.md) | 英 / 法 / 俄 / 西 文文档（同结构摘要） |
| [docs/default-config.yml](docs/default-config.yml) | 权威默认配置（编译产物实际序列化） |
| [docs/api-guide.zh.txt](docs/api-guide.zh.txt) | 插件作者 API 写法指南 |
| [docs/position-spec.zh.txt](docs/position-spec.zh.txt) | 自有位置写法规范（中 / 英 / 法 / 俄 / 西） |
| [docs/languages.md](docs/languages.md) | 多语言总入口与翻译文件 |
| [CHANGELOG.md](CHANGELOG.md) · [RELEASE_NOTES.md](RELEASE_NOTES.md) | 变更记录 / 发行说明 |

## 构建与验证

```bash
# 需要 .NET SDK 与 SCP:SL 专用服务器 Managed 目录（csproj 内可配置默认值）
dotnet build src/HintChorus.csproj -c Release -p:ManagedDir="<你的服务器>/SCPSL_Data/Managed"
```

```powershell
# 编译通过 ≠ 补丁装得上；逐类核验 Harmony 补丁
pwsh -File tools/verify-patches.ps1
```

## 许可与相关项目

本项目以 **CC0-1.0** 释出（公有领域献出，无附加条件），见 [`LICENSE`](LICENSE)；第三方内容与参考来源单独列在 [`THIRD-PARTY.md`](THIRD-PARTY.md)。

- [RueI](https://github.com/pawslee/RueI) — CC0 hint 框架；`offsets` 排版借鉴其“算偏移而非行基”思路
- [HintServiceMeow](https://github.com/MeowServer/HintServiceMeow) — MIT hint 框架，按坐标放置提示
- [LabAPI](https://github.com/northwood-studios/LabAPI) — 本项目所依托的服务端插件 API

> 与自行接管提示渲染的框架**二选一**：两者都需要独占同一条提示通道。
