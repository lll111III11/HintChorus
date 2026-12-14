---
title: HintChorus
---

# HintChorus

**SCP:SL 服务端 UI 虚拟层 · HC Virtual ID**

> A virtual UI layer for SCP:SL servers. Plugins keep calling the real hint / broadcast / console APIs; every call is assigned a deterministic **HC Virtual ID**, queued, and synchronized asynchronously before merged rendering.

> **当前版本 / Current: 15.0.0.0 (Beta, 2026-12-14)** — 适配 SCP:SL **15.0.0 公共测试版**（LabAPI 2.0 / DisplayKit）；**15.0.0 正式版尚未发布，仍在等待并跟进后续正式版**。新增 HTML + CSS 模板 → 游戏内 DisplayKit 元素 UI（按指定插件生效，EXPAS 已纳入）。
> **15.0.0.0 (Beta)** — adapted to the SCP:SL **15.0.0 public beta** (LabAPI 2.0 / DisplayKit); **the official 15.0.0 release is not out yet and this build will keep tracking it**. Adds HTML + CSS templates → in-game DisplayKit element UI for selected plugins (EXPAS included).

## 语言 / Languages

| 语言 | 文档 |
| --- | --- |
| 中文 | [完整中文文档](zh/README.md) |
| English | [English documentation](en/README.md) |
| Français | [Documentation française](fr/README.md) |
| Русский | [Документация на русском](ru/README.md) |
| Español | [Documentación en español](es/README.md) |
| 全部 22 种客户端语言 / All 22 client languages | [languages.md](languages.md) |

## 架构 / Architecture

1. **调用方以为在调真实 UI** — `SendHint` / `Show` / `SendBroadcast` / 控制台 / CASSIE / 管理端聊天 / 命中标记照旧调用，立即返回。
2. **实际进入 HC Virtual ID** — `UUIDv5(表面 | 程序集 | 注册点 | [IL偏移])`，一个 ID 一个独立信口，重启不变。
3. **异步同步** — 写入进入 `VirtualUiQueue`，主循环每 40ms 统一同步到信口，再由唯一写者合并渲染下发。
4. **结果** — 多插件互不覆盖、位置稳定、各自到期，插件零改动。

## 快速入口 / Quick links

- [默认配置 default-config.yml](default-config.yml)
- [API 写法指南 api-guide.zh.txt](api-guide.zh.txt)
- [位置写法规范 position-spec.zh.txt](position-spec.zh.txt)
- [补丁目标核验报告 patch-target-report.txt](patch-target-report.txt)
- [变更记录 CHANGELOG](../CHANGELOG.md) ｜ [发行说明 RELEASE_NOTES](../RELEASE_NOTES.md)
- [仓库首页 / Repository README](../README.md)
