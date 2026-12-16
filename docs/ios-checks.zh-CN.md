# iPhone Duo 真机验证指南

本分支改动了原生代码，需要重新构建、签名和安装。测试前先在电脑上完成 Steam 云同步并退出游戏，记下当前档位、已解锁的角色和各角色的最高进阶。将电脑和 iPhone 各自的存档备份到独立位置。

**冲突时以 Steam 为准。** 旧版只有时间戳，新版第一次遇到内容不一致的进度文件时会先备份手机副本，再采用 Steam 的版本。手动 Push 会替换云端存档，手动 Pull 会替换手机存档。排查时先看面板和日志，避免用这两个按钮测试连通性。

## 在另一台 Mac 上安装

Duo 全屏测试需要 Xcode 27.1 或更新版本。使用与电脑游戏相同版本的原版文件，保留原来的签名团队和 Bundle ID，避免装成另一个应用。测试时关闭脚本自动更新，让日志和代码版本一致。

```bash
git clone --branch fix/steam-progress-and-frame-diagnostics https://github.com/HQR2000/sts2-ios-launch.git
cd sts2-ios-launch
./build.sh --install --no-ota
```

上面的命令使用 Mac 上 Steam 的默认安装目录。如果游戏是从别处拷贝的，在最后一行加上 `--game "/你的游戏目录"`。若已克隆仓库，先确认没有未保存的改动，再运行 `git fetch origin` 和 `git switch fix/steam-progress-and-frame-diagnostics`。

## 只读检查 Steam 连接

如果日志里出现 `directory failed: socket ConnectionReset`，说明获取 Steam 服务器列表时连接被重置。客户端会在目录请求失败或超过 2 秒时，改用内置的 Steam 官方服务器，通过 443 端口建立加密 WebSocket 连接。证书和主机名仍由系统校验。下一次建立连接时会重新查询目录。

手机已保存 Steam 登录信息时，可以先保存并退出游戏，在 Xcode 中设置一次性启动环境变量 `STS2_CLOUD_CHECK_ONLY=1`，或在终端运行以下命令。将设备标识和 App 标识换成本机实际值。

```bash
DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer xcrun devicectl device process launch \
  --device "<设备标识>" --environment-variables '{"STS2_CLOUD_CHECK_ONLY":"1"}' "<App 标识>"
```

应用会尝试登录、列出云文件，并在内存中下载和检查选中的进度。检查不会执行同步、清除登录信息或上传存档。日志 `Documents/godot.log` 中的 `read-only check: downloaded and validated Steam profile` 表示云端进度可以读取。出现 `read-only check finished` 后应用会停在启动页，关闭该进程即可。使用 Xcode 启动时请先取消该环境变量，再正常启动检查档位。

## 仅在本机恢复备份

先备份手机存档并退出游戏。如果需要恢复手机上的进度并保留 Steam 现状，在应用容器创建空文件 `Documents/port_cloud/local_only`，再恢复相应档位的 `progress.save`。启动时主菜单会显示 `Steam Cloud · Paused`，本机所有档位都只在手机上读写。仅当准备好双向同步后，才在面板里选择 `Resume sync` 并确认。重新启动时若本地与 Steam 有冲突，将优先采用 Steam 进度。

## 依次验证

1. **旋转**。关闭系统方向锁。展开后在横竖屏之间切换，再折叠并向左右翻转。战斗中、从后台恢复时各试一次。检查手牌、能量球和结束回合按钮是否可见，点击位置是否准确。
2. **进度**。进入主菜单，打开 Steam Cloud 面板，核对账号、Profile 编号及 Progress verified。进入角色选择，逐项对照电脑上的角色和最高进阶，单人和多人分别核对。退出并重新启动，再验证一次。
3. **恢复连接**。断网启动后进入一局，恢复网络或切换 Wi-Fi 与蜂窝数据。游戏中不会自动替换正在使用的进度。回主菜单等待加载完成，再核对档位与角色。若面板显示错误，保留对应日志。自动备份位于应用文件目录的 `port_cloud/backups` 下，建议先复制出来。
4. **高刷卡顿**。在 Duo 内屏横屏、低电量模式关闭、相同画面设置和相近温度下，分别测试 120、60、30 FPS。尽量用同一种战斗，每档正常操作 30 秒、连续出牌和拖动 30 秒，再重复一轮。检查长按、目标吸附、拖回取消。每档结束后多停留 15 秒，让统计写入日志。如果需要重启应用，先保存当前日志。
5. **快速模式**。在设置 → 常规里切换 Fast Mode（快速模式），保持 FPS 不变，比较同样的出牌和结算动画。重启后确认选项保留。构建日志 `build/logs/patch-sts2.log` 的 `Fast Mode` 一行可辅助确认当前版本是否有对应控件。这个选项由游戏提供，未增加自定义倍速或额外 Mod。

## 查看日志

在 iPhone 的「文件 → 我的 iPhone → Slay the Spire 2」中把 `godot.log` 复制到 Mac，按测试帧率命名。无需手动记下卡顿时刻。

```bash
python3 tools/analyze_log.py ~/Downloads/godot-120.log
```

- **Steam connections** 显示连接、登录等阶段的失败次数。**last progress check** 显示游戏读档校验结果。只有连接成功仍不能说明解锁进度已读入。
- **Touch windows** 列出有触屏输入及之后一秒的统计，按每帧耗时相对目标预算的倍数排序。120 Hz 每帧约 8.33 毫秒，60 Hz 约 16.67 毫秒。对照 p95、p99 和超过两帧预算的比例，区分偶发停顿和持续掉帧。
- 慢帧的 GC pause、Metal 等待时间可能与逻辑或渲染耗时重叠。若主要耗时在 other，可再用 Instruments 的 Time Profiler 和 Metal System Trace 细分。旧版日志没有触控窗口，只能看到全局慢帧及最近的场景线索。
- 分享排查结果时优先提供脚本摘要。原始日志可能含账号信息，游戏文件、实际存档与安装包均应留在自己的设备上。

运行 `bash tests/check.sh` 可以在本地重复离线测试。脚本使用构建下载的 .NET 9 SDK 或系统的 dotnet，以及 Python 3。测试在临时目录模拟 Steam 与游戏存档，不使用真实账号。
