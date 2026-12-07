# 实验性任务栏嵌入（选项 C）

**状态：** 原型已实现  
**默认：** 关闭（`appsettings.json` → `ExperimentalTaskbarEmbed: false`）

## 风险声明（使用即表示知情）

- 非微软公开支持方案，Windows 更新后可能失效或错位  
- 可能引起杀软/EDR 关注  
- 极端情况下影响任务栏显示（一般仅影响本按钮）  
- **失败时自动回退**到仿造叠层，不阻塞主功能  

## 本原型实现了什么

| 项目 | 说明 |
|------|------|
| 技术 | `SetParent` 将入口窗挂到 `Shell_TrayWnd`（轻量嵌入） |
| 不是 | 向 `explorer.exe` 注入 DLL / 全局 `SetWindowsHookEx` |
| 原因 | 完整 DLL 钩子需原生模块与按 build 适配，单独迭代 |

完整 explorer DLL 注入列为后续可选阶段，不在本原型范围。

## 如何开启

1. 托盘右键 → **实验：嵌入任务栏**（会弹风险确认）  
2. 或编辑 `publish/appsettings.json`：

```json
{
  "ExperimentalTaskbarEmbed": true
}
```

然后重启程序。

## 回退

- 嵌入失败：日志写明原因，保持仿造 TopMost 按钮  
- 托盘取消「实验：嵌入任务栏」：立即 Detach 回仿造  

## 日志

桌面 `桌面整理工具-log.txt` 中关键字：

- `embed: try` / `embed: OK` / `embed: FAIL` / `embed: fallback fake`
