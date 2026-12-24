# 推送记录

## 2026-12-24 08:22:06 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：main
3. 实现内容：版本升级到 1.10.1；下载缓存清理范围限定为已添加到本软件的游戏，`SteamDownloadCleanupService.Scan` 支持按 AppID 集合过滤，仅保留列表配置（默认占位配置，开启「显示全部 Steam 游戏」时含全部可见配置）对应的 `steamapps\downloading\<AppID>` 与 `steamapps\temp\<AppID>`，其他 Steam 游戏缓存及无法归属 AppID 的散落文件不再列出或删除；列表页按钮改为「清理下载缓存」并按有残留的游戏数显示计数，弹窗标题、空状态与说明文案同步更新。
4. 验证结果：205 项核心回归测试通过（新增 2 项过滤测试）；App WinUI 3 x64 构建 0 警告 0 错误；本次先推送到 fork 仓库由 GitHub Actions 生成便携版与安装包产物用于测试。
5. 说明：推送前已合并最新 `origin/main`（无新增提交，快进无差异）；行内「清理」仍只针对该游戏并支持同时复位其 ACF 下载状态；本机构建缓存已清理，仅保留 `.dotnet` 与源码。

## 2026-12-23 15:57:50 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：main
3. 实现内容：版本升级到 1.10.0；新增删除配置（弹窗可选是否备份 ACF、是否清理占位文件，行内新增「打开位置」按钮定位 appmanifest）、添加游戏支持游戏名/AppID/链接查询（Steam 商店搜索接口 + 本地账号补全 SteamID64）、写入后退出/重启 Steam（设置页可开关并手动重启或退出）、下载残留清理（白名单扫描 `steamapps\downloading` 与 `steamapps\temp`，支持复位 ACF 更新状态）；新增 ACF 内容 SHA-256 校验防止扫描后被改写覆盖、真实游戏防误伤、ACF 备份列表/还原/全部清理管理。
4. 验证结果：203 项核心回归测试通过（新增 47 项）；App WinUI 3 x64 构建 0 警告 0 错误；自包含 win-x64 发布成功并确认产物包含 `SteamBuildIDManager.exe` 与 `SteamBuildIDManager.pri`；本机未做新对话框的人工 UI 冒烟，也未运行 Inno Setup 打包，安装包由 CI 验证。
5. 说明：删除配置时真实安装仅移除 ACF，占位清理仅在 `common\<installdir>` 全部为 0 字节文件且无重解析点时执行占位文件与空目录删除；删除备份命名为 `appmanifest_<AppID>_deleted_<时间戳>.acf`，仍受每 AppID 保留 5 份策略约束；「写入后自动重启 Steam」默认开启。

## 2026-11-11 17:30:00 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：main
3. 实现内容：版本升级到 1.9.3；按用户要求把安装程序改回双击即申请管理员权限（`PrivilegesRequired=admin`、`DefaultDirName={autopf}`），因为管理员模式下 Inno 的 `{tmp}` 位于 `C:\Windows\Temp`，`Administrators` 始终可写，可绕开此前「错误 5: 拒绝访问」的用户临时目录；保留「仅为我安装」选项与 `Start-Setup.cmd` 启动器兜底；CI 守卫与冒烟测试同步改回管理员口径（HKLM 卸载项）。
4. 验证结果：156 项核心回归测试通过；ISCC 编译成功并确认 `publish\steamcmd\steamcmd.exe` 打入安装包；CI 静默安装经管理员模式完成，校验 exe、PRI、SteamCMD payload、HKLM 注册项及卸载清理，并保留「拒绝写入 TEMP 后经启动器仍可安装」的回归测试。
5. 说明：此改动是对 v1.9.0 的定向回退；v1.8.0 同为管理员模式但当时报错文本未留存，因此建议实测顺序为「先直接双击安装包，失败再用 Start-Setup.cmd」。管理员模式下 SmartScreen 与 UAC 会先后出现，前者仍需代码签名才能消除。

## 2026-11-11 16:40:00 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：main
3. 实现内容：版本升级到 1.9.2；定位到「错误 5: 拒绝访问」是 Inno 在运行任何脚本代码之前解压自身到 `%TEMP%\is-XXXX.tmp` 导致，`.iss` 内无法拦截；新增 `Start-Setup.cmd` + `Start-Setup.ps1` 启动器，按四个候选目录依次验证可写性后设置 `TEMP`/`TMP` 再启动安装程序，保留完整向导界面；删除无效的 `InitializeSetup` 预检；启动器随便携版 zip 分发并作为独立 Release 附件；CI 增加幂等守卫与「拒绝写入 TEMP 后仍能通过启动器真实安装」的回归测试。
4. 验证结果：156 项核心回归测试通过；启动器本地实测两条路径——正常环境选中 `%LocalAppData%\SteamBuildIDManager\InstallTemp` 并正确传递给子进程、`TEMP` 指向无效路径时自动回退；CI 通过 `icacls` 拒绝写入后经启动器完成真实静默安装与卸载；本地沙箱使用虚拟 SID，`icacls` 拒绝对其无效，因此拒绝写入场景改由 CI 覆盖。
5. 说明：启动器只切换临时目录，不改系统安全设置；保留 `PrivilegesRequiredOverridesAllowed=dialog`，默认仍为免提权用户级安装。

## 2026-11-11 15:30:00 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：main
3. 实现内容：版本升级到 1.9.1；新增 `installer/sign.ps1` 代码签名管线（支持 PFX/Base64 PFX/证书指纹，SHA256 + RFC3161 时间戳，签名后校验，自动跳过已签名的 `steamcmd.exe`）；CI 增加可选签名步骤，由 `SIGNING_*` 密钥控制，未配置时不影响构建；README 新增「SmartScreen 提示说明」，如实说明提示成因、处理方式与 SignPath/EV/OV 方案差异。
4. 验证结果：156 项核心回归测试通过；签名脚本三条路径已实测——无证书时告警并正常退出、已签名文件正确跳过、配置证书但缺少 signtool 时明确报错而非静默产出未签名包；本机未安装 Windows SDK 的 signtool，实际签名动作由 CI 在 windows-latest 上覆盖。
5. 说明：SmartScreen 提示出现在安装包启动之前，程序内部无法消除，只有代码签名有效；本版本不改变程序功能。
