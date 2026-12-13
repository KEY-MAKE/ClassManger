# Codex / DeepSeek 交替开发记录

## 用户持续约束

- 两位代理按版本交替接手，先读最新源码与 Git 记录，不能把旧对话里的行为当作当前基线。
- 软件面向老师，保留内置 API 和开箱即用的方式；不要要求所有老师自行配置 Key。
- 用户已授权日常可逆改进自主推进，避免重复请求许可；面向外部发布、真实数据操作等按实际任务范围处理。

## 本次接手

基线：0.68，提交 `5ff848c`。用户指定下一版为 0.69，当前讨论其他功能的 UI 改造方案。

0.68 承接事项（由 DeepSeek 完成，本轮通过 Git 记录确认）：

- 取消 AI 工具轮次与请求次数上限；保留相关新增测试。
- 模型选择显示消耗档位，并扩展内置模型目录。
- 凭据处理更新为不落盘缓存。不得在 UI 改造时意外恢复旧缓存方式。

## 用户最新纠正（优先于初版设计）

- 用户不接受上一轮工作台重构和暖灰陶土色方向，认为风格过于模板化。
- 0.69 保留当前页面排版和操作习惯，改主题、修对齐与溢出，并加方便的小功能。
- 排座已有独立学生名单窗 → 跨窗口拖到座位的完整实现，必须保留；不能退回点击选人作为主要路径。
- 点名可增加快切减速、落定微弹等可关闭特效；其他页面使用轻量反馈。
- docs/V0.69-UI-PLAN.md 已按上述方向整体重写，旧五页草图被否定，不能照旧实施。

## 本轮交付

- `V0.69-UI-PLAN.md`：原版布局微调、蓝灰主题、点名特效、拖拽排座反馈与各页便利功能。
- 初版五页草图仅留作讨论历史，用户已否定；本次修订不新增改变原布局的草图。
- 此交接记录。

0.69 已按用户修订的「原版精修」方向完成。应用版本已同步；内置凭据、模型档位与无限轮次保持，AI 工具执行链路按用户追加需求增强。

实现：ClassicPage 主题、固定左栏操作、RollCallViewModel 点名特效/防重入与放大窗、SeatUndoHistory 快照撤销、独立名单窗未排过滤、SeatMapControl 原 Drop 路由反馈、OfficePageActions 快捷操作与 PhotoResultPreview。

Release 测试 352 项通过；隔离 WPF 样本检查与限制见 QA-v0.69.md。新截图在 docs/qa-v0.69-*，本地包为 publish/0.69/ClassManager.App.exe。当前交付会提交并推送 main/v0.69 触发 CI 发布，下一位请先检查 Git 与 Actions/Release 的实际状态。

注意：保留学生名单跨窗口拖拽、画布中键拖动、Shift+滚轮横向滚动，以及原有排座算法、讲台侧位、白底导出。不要把它们改回点击选人主流程或照旧工作台草图重构。

## 后续交付时更新此处

记录具体提交、变更范围、测试命令及结果、运行态截图、包路径与已知问题。尤其区分「已实现」「设计中」「未验证」，不要把 0.67 的截图或测试数沿用成 0.69 的证据。


## 0.69 AI 追加交付

用户追加要求换 AI 标识、提升工具调用、自动处理无 Python 环境并推送 0.69，已授权本轮发布。AiMark 为原创四书页环矢量；MainWindow 导航 Icon 必须用 WPF-UI ImageIcon，不接受普通 UserControl。

AgentPythonEnvironment：真实探测解释器，过滤 WindowsApps Store 别名；缺环境先解压内置，失败继续 PythonBootstrap；pip 需求直接准备完整用户级运行时。PythonBootstrap 自身串行，支持 3010 成功码，安装完成确认目标路径，不再修改用户全局 pip 配置。

AgentPythonRunner：AST 语法/顶层 import 预检，常用包映射经过现有安装确认准备；显式插入 _tools/python 兼容 ._pth；脚本只执行一次，失败返回结构化错误，取消 kill 子进程树；有界 stdout/stderr；比较工作区文件生成产物列表。无产品总轮次或任务时间上限。

AiFileTools.Agent 增加六个工具：inspect_environment、prepare_python、search_files、inspect_file、read_text、edit_text。文件工具不接受工作区外路径/目录链接；脚本不是 OS 沙箱。VM 在后台执行工具，确认窗回 UI Dispatcher，显示安装进度，解析 ok/exit code，多个脚本/PDF 文件可加入成果栏；每轮工具后沿用上下文压缩。

验收：352 项测试，强制内置 ._pth/真实 pip 安装/实际内置 API 工具链均通过；边界与证据见 QA-v0.69.md。tools/AgentSmoke --live 会消耗少量真实 API 用量，默认仅实际 Python 链路；全部使用隔离目录和虚构数据。没有卸载开发机 Python，未在干净 VM 执行完整安装器，勿声称此项实机通过。

发布工作流增加 setup-python 和测试门槛，Release 文案改为 docs/RELEASE-v0.69.md，更新清单说明不再直接插入提交信息到 PowerShell。


## 发布完成（2026-12-13）

- 实现提交：e789ccb40d4be8a7f716d1fb15a494c0b432c7b6；v0.69 标签指向此提交。
- main 与标签已推送。发布流程 https://github.com/KEY-MAKE/ClassManger/actions/runs/49052941299 全部成功。
- 正式 Release：https://github.com/KEY-MAKE/ClassManger/releases/tag/v0.69 ，已公开，包含 ClassManager.App.exe 与 version.json。
- 线上 EXE 83,633,104 字节；SHA256 36626ffff4451432a026bf2bc25f8da4ee0641e83fd6b187ee36c4f772ca0fe4。GitHub 附件 digest 与 docs/version.json 的大小、哈希完全一致。CI 与本机构建工具链可能有差异，本地包的哈希不用于线上更新。
- Actions 已将 0.69 更新清单写回 main（93cb7af），本地已快进同步。内置凭据文件与 Vault 源码未修改。
