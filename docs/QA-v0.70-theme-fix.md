# 0.70 AI 办公主题与 Logo 修正

保留豆包生成的三张 Logo 资源和空白欢迎页 80×80 大图。修正的是主题对应关系：浅色侧栏此前使用深色 Logo，深色消息栏原先仍用橘色 Logo；侧栏背景已回浅色，但它的文字、选中态和搜索框还残留深色固定值。

现在同一款 Logo 根据主题选择 `mark-ink.png` 或 `mark-white.png`，应用于导航、侧栏和助手消息。侧栏颜色跟随浅/深调色板；搜索框文字、底色、边框和焦点颜色也映射到同一组资源。未改变聊天区宽度、空态文案、Composer、右侧成果栏和对话存储行为。

- `dotnet build tools/AiOfficePreview/AiOfficePreview.csproj -c Debug --no-restore -v minimal`：成功，0 警告、0 错误。
- `dotnet test ClassManager.Tests/ClassManager.Tests.csproj -c Release --no-restore -v minimal`：352 项通过、0 失败、0 跳过。
- 真实 WPF 窗口预览：浅色 1400×850、深色 1024×640，均启动并渲染成功，无 XAML 异常；深色 204 条历史中 4 个可视容器，输入框仍在可视区域。`bindings.log` 为空。

截图：`qa-v0.70-ai-fixed-light.png`、`qa-v0.70-ai-fixed-dark.png`。这只是主题热修复，版本号与 0.69 已发布安装包未改。
