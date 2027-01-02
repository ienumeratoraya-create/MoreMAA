# MoreMAA

在 Windows 上用一个窗口管理多个 [MAA](https://github.com/MaaAssistantArknights/MaaAssistantArknights) 客户端。可以在同一台 MuMu 模拟器的两个标签页里运行《明日方舟》官服和 B 服，也可以使用多台模拟器。

**[下载 MoreMAA 1.2.1 · Windows x64](release/MoreMAA-1.2.1-win-x64.zip?raw=true)**　·　[首次使用](release/首次使用.txt)　·　[校验值](release/SHA256SUMS.txt)

![MoreMAA 主界面，双服演示数据](assets/preview.png)

## 使用

1. 安装 [.NET 桌面运行时](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)（建议 Windows x64 的 .NET 10）和[国内标准版 MuMu](https://mumu.163.com/)。MuMu 需要支持增强截图和触控。
2. 启动模拟器并自行登录游戏。同一台模拟器运行两个客户端时，开启后台保活，**两个标签页放在同一窗口**。拖成独立分屏可能抢走键盘焦点。
3. 将下载的压缩包解压到独立的可写文件夹，运行 `MoreMAA.exe`。已有 MAA 时可选择原版 `MAA.exe`。未检测到时，可确认从官方发布仓库下载并安装。
4. 首次在原版 MAA 设置日常任务并退出原版。回到 MoreMAA 刷新识别，在每个副本中检查关卡、理智药、基建、公招和信用购物后再启动。

## 功能

- 智能错峰和恢复原顺序。官服与 B 服可同时开始，分别在不同阶段换班。支持运行中排队、等待托盘退出和正常重开。
- 分别启动或停止客户端，限制并发数量，按本地时间定时执行。定时任务需要管理器保持运行。
- 手动在受管副本里点击 Link Start，也能在 MoreMAA 查看进度并请求停止。进度来自本地任务日志，可能有短暂延迟。
- 查看最近 500 次运行摘要，区分全部完成、部分出错和中途停止。实际奖励以游戏内为准。
- 在不同副本之间选择性同步任务。同步前备份，目标运行时等它退出再写入。
- 通过托盘查看受管窗口或统一启停。副本保留官方更新功能，也可从管理器同步官方稳定版。
- 启动前检查游戏包、显示编号以及增强截图与触控。无法确认隔离时请单独运行。直接从 MAA 手动启动不会经过管理器的这些检查。

## 双服智能错峰

在同一台 MuMu 上识别到两服后，点击「智能错峰」。这会一次性保存两个受管副本的日常顺序。之后手动启动或从 MoreMAA 启动都沿用各自顺序，手动调整不会被自动覆盖。

| 客户端 | 勾选全部常用日常时 |
| --- | --- |
| 官服 | 唤醒 → 基建 → 作战 → 公招 → 信用 → 领奖 → 更新数据 |
| B 服 | 唤醒 → 作战 → 公招 → 信用 → 基建 → 领奖 → 更新数据 |

仅重排已勾选的常用日常，保留任务参数。若正在运行，先等任务结束。两份副本都确认退出后才写入，有一端留在托盘时会提示等待。两份设置一起保存成功后，只重开原来已打开的副本，不自动执行日常。

「重新错峰」再次应用规则。「恢复原顺序」仅恢复首次错峰前的顺序。若增删了任务或切换了 MAA 配置，程序会在无法安全匹配时停止并提示。排顺序只能减少冲突机会，无法保证换班时段完全分开。

## 本地数据与升级

每个受管客户端使用独立的官方安装副本。首次从原版导入配置，之后分别保存。管理器会调整副本的连接、唤醒、远控、通知、计划和安全选项。原版安装不被覆盖。

请将 MoreMAA 与原版 MAA 放在不同文件夹。升级 MoreMAA 前退出管理器，保留原来的 `work` 目录。切勿将运行后的整个目录发给别人，里面有个人配置、连接标识、日志和备份。请分享原始下载包。

管理器只在本机回环地址监听 MAA 的轮询请求。安装和更新需要联网。不同版本的 MAA、日志格式或 MuMu 接口可能影响兼容性。

## 从源码构建

Windows x64，使用带有 .NET 7 Windows Desktop 目标包的 SDK。当前项目不需要额外 NuGet 包。发行程序允许使用更高版本的 .NET 桌面运行时。

```powershell
dotnet restore --configfile .\NuGet.Config
dotnet publish -c Release --no-restore -o .\bin\publish
```

在输出目录运行 `MoreMAA.exe`。参数 `--tray` 仅启动托盘，`--run` 按当前勾选运行。调试构建可用 `--preview` 在调试输出目录生成演示图。

## 项目关系

MoreMAA 是独立第三方管理器，与 MAA Team 无隶属或合作关系。游戏识别、自动作战和基建等功能由 MAA 提供。MoreMAA 分享包不含 MAA 本体、MAA 原图标、模拟器或游戏。界面在识别到本机 MAA 后，会读取其应用图标作组合显示。未安装时使用 M+ 标识。

MAA 的版权归原作者及相关权利人所有，MAA 软件采用 AGPL-3.0-only 许可，Logo 权利另行保留。使用前请了解项目用户协议和游戏运营商的相关规定。感谢 MAA Team 和所有贡献者。

[MAA 官网](https://maa.plus/) · [源码](https://github.com/MaaAssistantArknights/MaaAssistantArknights) · [文档](https://docs.maa.plus/) · [用户协议](https://github.com/MaaAssistantArknights/MaaAssistantArknights/blob/dev-v2/terms-of-service.md)
