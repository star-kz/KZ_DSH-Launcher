# K_launcher 全景方案总表
> 生成于五路评审（bug-r2 / perf / ux / features / installer）+ 两轮设计（F1-F24、R2 十五提案）交叉去重后。
> 各报告原文: review-bug-r2.md / review-perf.md / review-ux.md / review-features.md / review-installer.md / source-audit-report.md

## ✅ 已完成（历史，不再重复）
V4 source 插件修复+核心宽容补丁 | 启动器 v0.0.4→v0.0.6 | F4 体检 | F10 撤销删除 | F11 进度+取消 | F15 托盘气泡 | F16-F21 视觉 | 美化1-17 | 装前预检 | 启动看门狗+settingsScope 兼容层 | 安装器重写（双源下载/提权/注册表/双模式卸载） | 审计 R1 全部 P1/P2

## 🔧 待修问题
### P0（会丢数据，立即修）
1. 卸载器无目录专用性防护 —— 安装时拒绝关键位置/非空目录+写安装清单;卸载按清单删、删空才 rd

### P1（功能错误）
1. 双击"启动"拉起两个 web 进程（_busy 检查与置位间 await 竞态）
2. 翻页失败永久丢页（_fetchEndPage 提前赋值）
3. 退出启动器不杀在途子进程（孤儿 npm/powershell）
4. 完全卸载硬编码 ~/.dsh 无视 DSH_HOME,提权下删错账号
5. update-dsh.ps1 Sync-DshFamily 单包缺版本整体 throw → 版本错位
6. 启动链串行等两轮 node + 兼容补丁每次全扫 944 文件（加版本戳 O(1) 跳过）

### P2 精选（按性价比）
- UX 半日速赢: WireButtonPress/Hover 无调用点一行接入; DimText #8B8BA3→#66667A(2.80:1); 夜主按钮→#7C3AED; 侧栏 ToolTip; 体检窗随主题
- InspectBootLine 正则去行首锚定(带时间戳日志哑火); HashSet 加锁
- ComparePre 预发布比较反向(漏报更新); 翻页加载拽回顶部; 体检窗可多开
- perf: 日志聚合批量追加+TextBox 虚拟化; DecodePixelWidth 一行省 3/4 背景内存; MouseMove 节流; SortVersions 换 C# SemVer; 版本串行→并发; cordis.patch.yml 循环外读
- 安装链: net session 无限 UAC 循环; UAC 取消静默; Pack-DSH 夹带 pdb; 首启误报; 回滚覆盖混合树; 文档缺管理员说明

## ✨ 待实施功能
### 第一波(便宜高频)
1. WebUI 就绪一键/自动开浏览器(~40行)
2. 设置持久化 LauncherSettings.cs(~150行,多项前置)
3. 端口占用预检(~50行)
4. 日志内置查看入口(~10行起)
5. F1 更新前 changelog 预览

### 第二波(中改大收益)
6. 工具收纳模式(侧栏第六钮,新入口前置 UI)
7. GitHub Token+镜像加速(裸奔 60次/时限流)
8. 备份回滚 UI(回滚能力目前锁在 ps1)
9. 技能管理补全(SKILL.md 预览/删除/更新)
10. F5 一键诊断报告导出
11. F7 配置档案导出/导入(换机 5 分钟复原)
12. F3 会话浏览器
13. F22 仪表盘首页(2×2 统计卡+状态大灯)

### 第三波(按反馈挑)
F9 日志搜索/ANSI 着色 | F12 快捷键 | F23 副标题/空态/本地过滤 | F24 设置页集中化 | Web 运行中保活(带熔断) | 插件批量更新 | F6 多 DSH 根 | F14 深链

## ⚠️ 待拍板冲突
1. F13 开机自启 vs requireAdministrator 互斥 → 放弃 / 任务计划 / 权限模型大改
2. F8 启动器自更新: 提示式(稳) vs 改名法自替换(有风险)

## 推荐落地顺序
批1(安全止血): P0 + P1-1/2/3
批2(安装链): P1-4/5 + installer P2
批3(体验速赢): UX 半日批 + 功能第一波 + perf 一行改动
批4(功能深耕): 第二波 + perf 深水区
