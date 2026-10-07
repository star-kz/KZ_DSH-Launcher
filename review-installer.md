# 安装交付链审查报告 —— review-installer.md

审查范围：DSH Install\installer.ps1、uninstall.ps1、安装DSH.cmd、卸载DSH.cmd；K_launcher\app.manifest、K_launcher.csproj（DeployToDshGui Target）；打包根 Pack-DSH.ps1、打包安装包.bat、update-dsh.ps1、update-dsh.cmd、dsh.cmd、start-dsh-webui.ps1、启动DSH.bat、启动DSH-WebUI.bat、各 README/使用说明。
交叉参考：MainWindow.xaml.cs（更新调用链）、DshPaths.cs（DSH_HOME）、App.xaml.cs、AppVersion.cs、GUI 根目录实际文件清单、node_modules\@deepseek-ai 实际版本（全部 0.1.7-rc.1 锁步）。

已验证无问题（不再赘述）：全部 .ps1 均 UTF-8 BOM ✓；全部 .cmd/.bat 纯 ASCII 无 BOM ✓；卸载DSH.cmd 已正确剥离 %~dp0 末尾反斜杠 ✓；MainWindow 更新前用 IsSafeToken 校验版本号防注入 ✓；launcher 更新前挡自己的 web 进程（_webRunning）✓；卸载DSH.cmd 对 A/B/C 取消、marker 校验失败均安全中止 ✓；zip 中文条目名（.NET ZipArchive 带 UTF-8 标志位）与 tar/Expand-Archive 解压兼容 ✓；DSH_ICO.ico 以 pack 资源嵌入 exe，打包排除 *.ico 无损 ✓。

---

## P0（不可逆数据丢失风险）

### 1. 安装目录无"专用性"防护，卸载会 rd /s /q 整个所选目录（含桌面/盘根/系统目录）
- 文件+行号：
  - installer.ps1:34-53（FolderBrowserDialog 任意选目录，New-Item -Force 直接接受，无非空检查、无系统目录黑名单、无强制子目录）
  - uninstall.ps1:38-44（marker 仅校验 node_modules\@deepseek-ai\dsh\lib\bin.js 存在）
  - uninstall.ps1:69（Start-Process cmd /c "... rd /s /q \"$InstallDir\""）
- 问题：marker 校验只证明"目录里有 DSH"，不证明"目录里只有 DSH"。用户若把安装目标选成 桌面 / 文档 / D:\ 盘根 / C:\Windows（安装器是管理员，都能写），卸载时整个目录被递归强删——桌面上全部用户文件、盘根全部内容被清空。
- 触发条件：安装时在目录选择框里选了任何已有其他内容的目录（选"桌面"是常见误操作），之后从应用列表或 卸载DSH.cmd 卸载。
- 修法建议（只描述）：
  a) installer 侧：拒绝装到已知关键位置（桌面/文档/用户配置根/盘根/%WINDIR%/%ProgramFiles% 根本身），目标目录非空时二次确认或直接拒绝，默认建议并自动建专用子目录（如 <所选>\DeepSeekHarness）；
  b) 安装时在目标目录写一个安装清单/标记文件（如 .dsh-install-manifest.json，列出释放的顶层条目）；
  c) uninstaller 侧：除现有 marker 外再加关键位置黑名单硬拒绝；优先按清单逐个删除，目录仅在删空后才 rd；无清单时若发现目录含清单外顶层条目则中止并提示手动处理。

---

## P1（功能错误）

### 2. uninstall.ps1 的"完全卸载"无视 DSH_HOME，定制后用户数据全部残留
- 文件+行号：uninstall.ps1:60（$dshHome = Join-Path $env:USERPROFILE '.dsh'）
- 对照：update-dsh.ps1:14、start-dsh-webui.ps1:11、DshPaths.cs:43-45 都尊重 DSH_HOME 环境变量；安装说明-README.txt:42-43 还向用户宣传了 DSH_HOME 可覆盖。
- 问题：B 模式承诺"连同对话记录、技能、插件、配置一起删除"，但用户设过 DSH_HOME 后，真实数据在 DSH_HOME 指向处，卸载器只删 ~/.dsh（可能根本不存在）→ "完全卸载"实际留下全部数据，且 UI 显示"卸载完成"。反向场景（OTS 提权，用管理员账号给标准用户提权）：$env:USERPROFILE 解析成管理员的 profile，会删掉**管理员的** .dsh 而放过用户的——既误伤又漏删。
- 触发条件：用户配置了 DSH_HOME；或以其他管理员账号过 UAC。
- 修法建议：读 DSH_HOME（Machine 与 User 两级都查）并回退 ~/.dsh；安装时把生效的 home 路径写入卸载注册表项（自定义 value），卸载时以注册表记录为准；OTS 场景以注册表记录而非提权账号的 USERPROFILE 为准。

### 3. update-dsh.ps1 Sync-DshFamily 把全部 @deepseek-ai/dsh-* 强绑同一版本号，任一缺版本即整体炸更新
- 文件+行号：update-dsh.ps1:298-315（Sync-DshFamily，specs = 每个 dsh-* 目录名 + "@" + $Version，--no-save）、update-dsh.ps1:319-320（失败即 throw）
- 问题：当前 200+ 个 dsh-* 包确实 0.1.7-rc.1 锁步，但该函数假设"未来每个 dsh-* 包都发布每一个版本号"。只要某版本某个包缺席（npm E404），npm install 非零 → throw → 此时主程序 dsh 已更新（第 291 行已 --save 装上），而 Sync-ProfileAi（第 324 行）和插件兼容步骤被跳过 → 安装根目录与 C 盘 profile 版本错位。Backup-OldVersion（269-270）虽做了备份，但脚本内没有任何自动回滚路径，只能靠下次跑 启动DSH-WebUI.bat 的预检来发现。
- 触发条件：目标版本里任一 dsh-* 包没有对应版本号（预发布线最容易发生）。
- 修法建议：单包失败降级为该包的 latest 可解析版本并告警，而不是整体 throw；或把 Sync-ProfileAi 放进 finally 保证 profile 至少同步主版本；throw 前在日志里明示"可用 <版本>+Backup 回滚"。

---

## P2（体验/健壮性问题）

### 4. 安装DSH.cmd 用 net session 判管理员，Server 服务被禁用时无限 UAC 循环
- 文件+行号：安装DSH.cmd:8-13
- 问题：net session 依赖 LanmanServer 服务；加固系统禁用该服务后，即使已是管理员也返回非零 → 走到第 11 行再次 RunAs 自己 → 弹 UAC → 循环。installer.ps1:12 自身的 IsInRole 判断是健壮的，cmd 这层是多余且更脆的前置检查。
- 触发条件：Server 服务被禁用/异常；用户连续点"是"。
- 修法建议：删掉 cmd 层检查直接调 installer.ps1（ps1 自提权已完备）；或提权重入时传参（如 --elevated）防止二次提权；或改用 whoami /groups 判等更可靠的判据。

### 5. 安装DSH.cmd 提权被取消时静默关窗
- 文件+行号：安装DSH.cmd:11-12
- 问题：用户双击后拒绝 UAC，powershell -Command 里的 Start-Process 抛错返回非零，cmd 直接 exit /b——窗口一闪而过，没有任何"已取消"提示。对比 installer.ps1:19-22 直跑路径有提示+暂停，cmd 路径反而没有。
- 触发条件：双击入口 + UAC 点"否"。
- 修法建议：第 11 行后判 ERRORLEVEL，非零则 echo 取消原因 + pause 再退出。

### 6. 安装DSH.cmd 提权重启用单引号包路径，路径含撇号即断链且无声
- 文件+行号：安装DSH.cmd:11（Start-Process -FilePath '%~f0' -WorkingDirectory '%~dp0'）
- 问题：%~f0 展开后嵌入单引号字符串。路径含 '（如 D:\Bob's Tools\）时 PowerShell 解析直接报错，且第 12 行立即 exit /b，错误一闪而过。中文/空格路径本身无碍（cmd 传 Unicode 命令行，单引号内安全），唯独撇号致命。
- 修法建议：改用双引号形式并转义（PowerShell 双引号内反引号或替换 ' 为 ''），或干脆删检查走 installer.ps1 自提权（其 -File "%path%" 双引号不受撇号影响）。

### 7. installer.ps1 覆盖式解压，重装/换目录重装留下陈旧文件
- 文件+行号：installer.ps1:176-185（tar -xf / Expand-Archive -Force 均为覆盖语义）
- 问题：目标目录已有旧版本时，新包只是覆盖写入，新版里已删除的旧文件残留（旧插件、旧 dsh 包文件），可能与新版产生意外解析。也无"目标目录非空"提示。
- 触发条件：用户把安装器指向已有 DSH（或任何非空）目录。
- 修法建议：检测目标目录已有 marker（bin.js）时提示"检测到已有安装，将覆盖合并"并建议先卸载/换目录；或先清空由清单管理的子树再解压。

### 8. 安装/卸载的桌面快捷方式在 OTS 提权下落错用户
- 文件+行号：installer.ps1:214（[Environment]::GetFolderPath('Desktop')）、uninstall.ps1:55
- 问题：标准用户输入管理员凭据过 UAC 时，提权进程的身份是管理员，快捷方式建在管理员桌面、卸载时也从管理员桌面删——真实用户桌面上既看不到也删不掉。
- 触发条件：标准用户 + 管理员凭据提权（over-the-shoulder）。
- 修法建议：写到公共桌面 C:\Users\Public\Desktop（管理员可写、全员可见），卸载时两处都清。

### 9. uninstall.ps1 后台两段式 rd 无验证、无重试、失败不可见
- 文件+行号：uninstall.ps1:69
- 问题：ping 3 次≈2 秒的固定等待对"DSH 进程刚被强杀、句柄未释放完"不一定够；rd 在隐藏窗口里跑，失败（文件占用/权限）无人知晓，第 72 行已抢先宣布"卸载完成"。另外路径含 % 时会被 cmd 环境变量展开吃掉（罕见目录名）。
- 触发条件：杀进程后句柄释放慢；杀毒软件扫描占用；路径含 %。
- 修法建议：后台脚本改为循环重试（如 rd 失败则 sleep 再试，上限 N 次），结束后把结果/残留写回本目录外的日志或注册表；前台提示"如有残留请手动删除 安装目录"。

### 10. uninstall.ps1 无条件删除注册表卸载项，多实例安装互相拆台
- 文件+行号：uninstall.ps1:54；installer.ps1:240（固定键名 DSH-DeepSeekHarness）
- 问题：装两份 DSH（不同目录）时第二份覆盖同一注册表键的 InstallLocation；卸载其中任一份都把键删掉，另一份从此失去卸载入口。
- 修法建议：卸载前校验注册表 InstallLocation 与本目录一致才删键；installer 检测到键已存在且指向别处时提示或直接换用带哈希后缀的键名。

### 11. uninstall.ps1 的 node 进程匹配大小写敏感，漏杀导致残留
- 文件+行号：uninstall.ps1:49-51（$_.CommandLine.Contains($InstallDir)，序数比较）
- 问题：命令行里路径大小写/8.3 短名与 $InstallDir 不一致时匹配失败 → 运行中的 dsh 存活 → 其加载的 .node 原生模块（node-pty/sharp/sherpa-onnx 等）锁文件 → 第 69 行 rd 删不干净 → 静默残留。
- 修法建议：统一 Path.GetFullPath 后 OrdinalIgnoreCase 比较；rd 后验证目录是否已空。

### 12. Pack-DSH.ps1 未排除 *.pdb，DSH-Launcher.pdb 会打进安装包
- 文件+行号：Pack-DSH.ps1:86-95（Test-SkipEntry 只排 Pack-DSH.ps1/打包安装包.bat/*.log/*.ico/*+Backup）；实证：打包根目录现存 DSH-Launcher.pdb（68808 bytes，由 K_launcher.csproj:39 同步过去）
- 问题：发布包携带调试符号（约 68 KB，含源码路径/行号信息），无运行价值。
- 修法建议：Test-SkipEntry 增加 *.pdb 排除；或 csproj Deploy 目标不同步 pdb。

### 13. Pack-DSH.ps1 关键文件检查不覆盖卸载器与 contrib，漏装无报错
- 文件+行号：Pack-DSH.ps1:47-60（$critical 无 uninstall.ps1/卸载DSH.cmd/contrib）；installer.ps1:230-255（Copy-Item 卸载器在 try/catch 里，源缺失被静默吞掉，随后注册表 UninstallString 仍指向不存在的文件——其实 Copy 抛错会连注册表写入一起跳过，最终产物是"装好了但应用列表无入口/入口指向缺失文件"）
- 问题：打包阶段不验证 DSH Install 目录里的 uninstall.ps1 / 卸载DSH.cmd / 使用说明.txt 是否存在；也不验证源码目录 contrib\dsh-settings-scope-shim（启动看门狗自动装兼容层依赖它）是否齐。
- 修法建议：打包时增加外层目录关键文件检查（uninstall.ps1、卸载DSH.cmd、安装DSH.cmd、使用说明.txt）和内层 contrib 检查，缺失即中止。

### 14. start-dsh-webui.ps1 全新安装首启必然误报"[C] 缺失"并进入修不好的修复流
- 文件+行号：start-dsh-webui.ps1:64-75（$cCritical 检查 profiles\web\* 与 profiles\node_modules\@deepseek-ai\dsh\*）、129-153（Repair-C 对不存在的 profRoot 直接跳过）
- 问题：新装机器 ~/.dsh 尚未由 dsh 首次运行创建，完整性检测必然报 6 项 [C] 缺失 → 提示用户修复 → Repair-C 因目录不存在而跳过同步 → 复检仍缺 → "仍有 N 个问题"，用户首启即被吓且修复无效。
- 触发条件：安装后第一次用 启动DSH-WebUI.bat（bat 路径用户）。
- 修法建议：profiles 根目录不存在时判定为"首启"，跳过 [C] 检查（或先跑一次 dsh 初始化再检）。

### 15. start-dsh-webui.ps1 回滚是覆盖式复制，产生新旧混合树且假报成功
- 文件+行号：start-dsh-webui.ps1:256-261
- 问题：回滚 = 把 *+Backup 内容 Copy-Item -Force 盖回去——新版独有文件（新版新增的包/文件）不会被删掉，回滚后是新旧混合 node_modules；且全程 -ErrorAction SilentlyContinue，失败也打印"回滚完成"。
- 修法建议：回滚前先删备份清单对应的顶层条目（尤其 node_modules\@deepseek-ai）再复制；去掉 SilentlyContinue 并逐项校验。

### 16. 启动器更新只挡自己启动的 web，挡不住外部 bat 启动的 dsh
- 文件+行号：MainWindow.xaml.cs:1106-1110（仅查 _webRunning）
- 问题：用户另开窗口跑 启动DSH-WebUI.bat 时，启动器里点更新 → npm install 覆盖正在使用的 node_modules → EBUSY/写一半 → 安装根目录损坏（下次完整性检测只能查出"缺失"，查不出"半个包"）。
- 修法建议：更新前复用 uninstall.ps1:49-51 的思路扫描命令行含安装根目录的 node 进程，发现即拒绝更新并提示。

### 17. app.manifest requireAdministrator 全程提权 + 全部文档未提
- 文件+行号：app.manifest:8；文档侧：使用说明.txt、DSH-Launcher-README.md、DSH安装包README.md 全文无一字提到 UAC
- 问题：(a) 用户每次双击 启动DSH.bat/桌面快捷方式都弹 UAC，无文档解释，易误判为异常；(b) 启动器 spawn 的 node/dsh web/全部插件进程树都继承管理员权限，第三方插件供应链代码直接获得完整系统权限，攻击面显著放大；(c) 提权进程在用户 profile 里写出的文件（如 pnpm install 产物、~/.dsh 下更新同步的文件）属管理员组，未来若改回非提权运行可能批量撞权限；(d) 当前无开机自启功能，暂无冲突，但若日后用 HKCU Run 键实现自启，requireAdministrator 程序会被 Windows 静默拒启。
- 修法建议：文档写明"启动器需要管理员及原因"；中期评估把提权收缩到更新/装 Node 等具体操作（主界面 asInvoker + 按需 RunAs），web 运行态保持普通权限。

### 18. K_launcher.csproj DeployToDshGui 硬编码绝对路径，换机器即错
- 文件+行号：K_launcher.csproj:32（D:\AI_Workplace\DeepSeek Harness GUI）
- 问题：任何其他开发者/路径布局下，build 会静默创建并写入这个不存在的目录（Copy 自动建目录），或拷到错误位置；且该 Target AfterTargets="Build" 每次构建都跑，DSH-Launcher.exe 正在运行时 Copy 直接让 build 失败。
- 修法建议：改成相对路径（$(MSBuildProjectDirectory)\..\DeepSeek Harness GUI）或可被命令行 /p:DshGuiDir= 覆盖的属性；目录不存在时跳过并告警而非创建。

---

## P3（建议/小项）

19. installer.ps1:15-16,23：提权重发时 -InstallDir 若为相对路径，提权后 CWD 变 System32 → 装到错误位置；末尾带反斜杠的 InstallDir（"D:\DSH\"）在重发命令行里 \" 转义吞掉引号导致参数断裂；取消提权后 exit 0 对调用方谎报成功。建议：重发前 Resolve-Path 成全路径并 TrimEnd('\')；取消路径 exit 非零。
20. installer.ps1:140-146：msiexec 失败（如 1603）仅警告，流程继续并最终照常打印"安装完成"（162-165 另有"未能定位 node"警告，但两处信息割裂）。建议：node 最终不可用时把结尾横幅降级为"安装未完成/需手动装 Node"。
21. installer.ps1:240-251：注册表项缺 InstallDate/QuietUninstallString/URLInfoAbout（应用列表体验项，纯增量改进）。
22. update-dsh.ps1:1,82-83,289：注释与日志仍写"E 盘"（现打包根在 D:\AI_Workplace），日志误导排障。
23. update-dsh.ps1:111-141 + start-dsh-webui.ps1:244-270：*+Backup 备份目录只在走 bat 启动路径时清理；纯启动器用户永不触发该清理，备份目录无限累积（Pack-DSH.ps1:93 已排除入包，仅吃本机磁盘）。
24. update-dsh.ps1:151 / start-dsh-webui.ps1:105-106：dsh-settings 兼容性正则 ^0\.1\.2- 已落后于现行 0.1.7-rc.x——dshmarket 旧版兼容检测对今后版本事实上失效（死代码化）。
25. 打包根 package.json:13："private": "true" 是字符串不是布尔（npm pkg set 产物被手改过），建议改回 true。
26. 全部 .cmd/.bat 是 LF 行尾（无 CR）：当前无 goto/标号可用，但一旦将来加 goto/call 标号会踩 cmd 解析坑，建议统一 CRLF。
27. dsh.cmd:3：%~dp0 自带尾反斜杠再拼 \node_modules → 路径含双反斜杠（无害但难看）；%* 透传对含 & | 的畸形参数会断（CLI 通用限制）。
28. 打包安装包.bat:1-5：无 exit /b %ERRORLEVEL%，最后一句是 pause → 无论打包成败对外都返回 0。
29. 文档不一致：DSH安装包README.md:23-25 仍说外层包叫"DSH Install直装.zip"且"用 Compress-Archive"（现为 DSH启动器安装包-<版本>.zip、ZipArchive、条目平铺无文件夹层级）；README:44 说包内含 DSH_ICO.ico（实际被 *.ico 排除）；README:342 与 安装说明-README.txt:49-50 把 D:\AI_Workplace\... 开发机路径写给最终用户；所有文档均未提及卸载入口（应用列表/卸载DSH.cmd）。
30. uninstall.ps1:31：全角输入法下输入Ａ/Ｂ/Ｃ 不匹配任何分支 → 视为取消（方向安全，但中文用户易困惑），建议 Trim 后把全角转半角再比较。
31. Pack-DSH.ps1:88-89 两行排除规则重复（89 的 basename 正则已覆盖 88）；117/170 行 ReadAllBytes 整文件入内存，遇到大原生 dll 有瞬时内存尖峰；打包中途崩溃会留下半个 dsh-package.zip（下次运行会被当 .bak 挪走，影响有限）。
32. Pack-DSH.ps1 外层分发包条目平铺（$rel = $f.Name，无顶层文件夹），用户解压到拥挤目录会散落一地，建议外层包加一层 "DSH Install\" 前缀。

---
## 结论
交付链主干（提权→解压→校验→注册→卸载）设计完整、中文编码处理（BOM/ASCII 分工）到位、注入面（版本号 IsSafeToken、卸载 marker）有基本防护。最需优先处理的是 **#1 安装目录专用性防护（P0 数据丢失）**、**#2 DSH_HOME 完全卸载漏删（P1）**、**#3 Sync-DshFamily 单版本号强绑（P1）**；其次是 cmd 提权链的三个边界（#4/#5/#6）与打包检查缺口（#12/#13）。
