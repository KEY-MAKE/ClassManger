# v0.69 原版精修与实用交互验收

日期：2026-12-13。基线为 0.68 / `5ff848c`，按照用户修订后的方案实施。

## 改动范围

- 保留主导航、模块位置、左设置/右内容的原布局，沿用蓝色强调；统一灰白/深灰主题、字体、按钮尺寸、边框及表格。
- 点名仍在左下显示本次姓名，结果区固定可见。新增关闭/轻量/动感特效，候选快切后只提交一次真实点名；顺序模式不随机快切。音效默认关闭，效果设置持久化。
- 新增名单定位与临时放大结果窗，共用当前 ViewModel、F5 与点名记录。取消、切页和重复点击不额外记名；悬浮球通知同步结果与统计。
- 排座继续从独立学生名单窗跨窗口拖姓名到座位。新增目标高亮、落座淡出反馈、名单已排状态和「只看未排」过滤。
- 排座新增 Ctrl+Z 撤销（最多 20 条会话内快照），恢复座位、行列、间距、标签和讲台侧位。右键清空可撤销，已有点击确认操作保留。
- 名单浮窗随导入/排座/撤销更新，关闭可找回，按当前显示器工作区约束位置。排座和点名 ViewModel 缓存，课件任务切页返回后保留状态。
- 课件、PDF、照片生成的主要动作固定在各自左栏底部；多按钮行可换行。原组件预下载、设置和日志入口保留。
- 文件路径框增加右键打开、定位、复制完整路径；课件增加打开试卷/答案、输出名提示、打开生成课件；PDF 显示结果文件名、打开输入及复制日志。
- PDF 说明准确区分本机转换与可选 AI 整理，AI 整理开关的默认行为不变。
- 证件照保留左侧原图/规格/底色，右侧增加真实结果预览、文件名与实际像素尺寸；双击结果打开。日志可展开并复制，图像切换短暂淡入。

内置 API、凭据加载、加密凭据、0.68 模型档位和无限轮次出口保持。AI 工具与工作提示按本次追加需求增强。导出与打印仍使用原来的独立白底绘制规范。

## 自动化与运行验证

- `dotnet test ClassManager.Tests/ClassManager.Tests.csproj -c Release --no-restore -v minimal`：352 项通过，0 失败、0 跳过。
- 新增行为测试覆盖点名快切只提交一次、连续调用防重入、取消、顺序/无特效模式、仅未点名、设置兼容；排座快照边界、讲台位/间距/标签恢复、拖放/清空/自动排座/行列修改撤销。
- 使用 `tools/AiOfficePreview --classic` 运行真实业务页，隔离名单、路径与图片，避免读取教师数据和调用真实模型。
- 本轮 8 组交互记录合计 30 个检查全部通过，10 个页面外观组合的绑定日志均为空。运行态检查包括姓名定位、结果区可见、放大窗共用命令；画布 Drop 坐标到页面/VM 的实际路由、无效/占用落点、名单过滤与撤销恢复、讲台位保留；课件结果路径；照片真实像素预览和缺失文件恢复。
- 五个页面分别在浅色/深色和 1024×640 / 1400×800 组合下渲染。复制到 docs 的 PNG 是真实 WPF 渲染，不是先前被否定的网页草图。
- 函数测试和内部画布 Drop 路由不等同于真实鼠标跨窗口的完整手工操作；现有 DragDrop.DoDragDrop 与 DataFormats.Text 传递方式保留。

## 本地交付

本地单文件包已生成并通过 --version 启动校验（退出码 0，ProductVersion 0.69）：`publish/0.69/ClassManager.App.exe`，自带 win-x64 .NET 运行时。版本号、AssemblyVersion 与 FileVersion 同步为 0.69。

发布流程：提交后推送 main 与 v0.69，GitHub Actions 再执行回归测试、构建并生成更新清单和 Release；当前线上状态以仓库 Actions 与 Release 为准。内置凭据不变。运行截图使用虚构名单与人像占位图，课件/PDF 示例不能作为生成质量证据。

## 复现

```powershell
dotnet test ClassManager.Tests/ClassManager.Tests.csproj -c Release
dotnet run --project tools/AiOfficePreview -- --classic --module=roll --small --capture --exercise
dotnet run --project tools/AiOfficePreview -- --classic --module=seat --dark --small --capture --exercise
dotnet run --project tools/AiOfficePreview -- --classic --module=exam --capture --exercise
dotnet run --project tools/AiOfficePreview -- --classic --module=pdf --small --capture
dotnet run --project tools/AiOfficePreview -- --classic --module=photo --dark --capture --exercise
```

运行产物在 `.tmp-ai-preview/classic/`：PNG、尺寸记录、交互检查与绑定日志。默认验收主机 DPI 为 100%；125%/150% 及真实跨显示器混合 DPI 未实机验证，需要在学校目标环境复核。原版五页外观验收没有调用真实 API，也没有重新跑大型 OCR/抠图模型下载。AI 本轮另做真实 API 小任务，记录如下。

截图示例：`qa-v0.69-roll-light-small.png`、`qa-v0.69-seat-light-wide.png`、`qa-v0.69-photo-light-wide.png`。


## AI 执行能力追加验收

- 原创「书页环」AI 标识：导航使用 ImageIcon + DrawingImage，页面使用同一 Geometry 的 AiMark；真实 WPF 浅色宽屏和深色小窗口运行通过，没有 XAML/绑定报错。截图为 qa-v0.69-ai-light-wide.png 与 qa-v0.69-ai-dark-small.png。
- 新增 12 个执行测试，覆盖缺少候选 Python、内置准备失败后进入 bootstrap、需要 pip 时准备完整环境、缺库预检不执行用户代码、依赖准备后只执行一次、工作区扩展导入、非零退出状态、脚本产物、取消终止进程、有界日志、文本分页与唯一修改、错误参数和路径越界。
- 完整 Release 回归 352 项通过，0 失败、0 跳过；包含 0.68 的连续 21 轮工具调用/22 次请求测试，未增加产品总轮次限制。
- tools/AgentSmoke 默认离线模型、实际运行 Python：强制先选择内置 ._pth 运行时，能导入工作区模块；随后发现缺少 xlsxwriter，经现有安装确认回调准备完整 Python/pip并从镜像装入当前工作区，生成有效 OOXML Excel、回读并产生文件卡。
- 实际内置 API 任务（仅虚构样本 A/B，95/82）完成 inspect_environment → run_python → inspect_file → read_file，生成 AI验收.xlsx，回读分数正确。没有改动或输出凭据。此验收证明本次链路可用，不代表每个模型、文档格式均可稳定完成。
- 临时证据（不入库）：.tmp-agent-smoke/20261213-093438/result.json（真实模型）、.tmp-agent-smoke/20261213-093805/result.json（强制内置与实际安装）。
- 环境缺失分支使用可注入运行时模拟测试，未卸载本机 Python，也未在全新 Windows 虚拟机上实际运行完整安装器。实际测试了内置运行时和真实 pip 安装；学校无 Python 电脑的全新安装仍需实机复核。
- 动态 import、函数内部 import 不做静态缺库自动安装，由模型根据真实 stderr 修复。未知 import 不会直接当作包名安装。脚本失败后不自动重放，避免重复副作用。
- 工作区文件工具检查路径与目录链接；Python/Node 是本机进程，工作区是 cwd，不能当作操作系统沙箱。保留现有删除类 Python 脚本确认。
- 本地最终包：publish/0.69/ClassManager.App.exe，83,579,146 字节，ProductVersion 0.69，--version 退出码 0；SHA256 d3ce319175f048f4f3d621352abd8263fe8ac8e6d36f201c1ed44ca67812a156。线上包由 CI 重新构建，以线上 version.json 的哈希为准。


## 发布完成（2026-12-13）

- 实现提交：e789ccb40d4be8a7f716d1fb15a494c0b432c7b6；v0.69 标签指向此提交。
- main 与标签已推送。发布流程 https://github.com/KEY-MAKE/ClassManger/actions/runs/49052941299 全部成功。
- 正式 Release：https://github.com/KEY-MAKE/ClassManger/releases/tag/v0.69 ，已公开，包含 ClassManager.App.exe 与 version.json。
- 线上 EXE 83,633,104 字节；SHA256 36626ffff4451432a026bf2bc25f8da4ee0641e83fd6b187ee36c4f772ca0fe4。GitHub 附件 digest 与 docs/version.json 的大小、哈希完全一致。CI 与本机构建工具链可能有差异，本地包的哈希不用于线上更新。
- Actions 已将 0.69 更新清单写回 main（93cb7af），本地已快进同步。内置凭据文件与 Vault 源码未修改。
