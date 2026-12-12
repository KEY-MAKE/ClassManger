# AI 办公离线验收

运行真实的 MainWindow、AiOfficePage 和 Markdown 控件，使用独立临时目录与模拟流式模型。不会读取用户的会话、修改安装信息、检查更新或消耗内置 API 额度。

```powershell
dotnet run --project tools/AiOfficePreview
dotnet run --project tools/AiOfficePreview -- --capture --empty
dotnet run --project tools/AiOfficePreview -- --capture --pane --docx
dotnet run --project tools/AiOfficePreview -- --capture --dark --small --pane
dotnet run --project tools/AiOfficePreview -- --capture --long
dotnet run --project tools/AiOfficePreview -- --capture --exercise
```

`--capture` 在渲染后保存 PNG、布局尺寸与错误日志，然后退出。`--small` 使用 1024×640，默认 1400×850；`--long` 构造 204 条消息；`--exercise` 检查输入高度、Markdown、滚动跟随、阅读位置、回到最新、草稿与导航状态。产物位于仓库根 `.tmp-ai-preview/`，已被 Git 忽略。

模拟数据仅供界面与交互验收，不代表真实模型的输出质量或 Office 保真排版能力。
