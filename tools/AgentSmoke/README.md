# AI 执行链路验收

```powershell
dotnet run --project tools/AgentSmoke
dotnet run --project tools/AgentSmoke -- --live
```

默认强制使用已解压的内置 Python，导入工作区模块，然后测试缺少 xlsxwriter 时的真实 pip 安装、Excel 生成、回读和成果卡。安装包只放在本次隔离工作区，若机器没有完整 Python 则会调用产品自动准备流程。测试回调自动允许本任务安装。

`--live` 额外调用内置 API，使用虚构成绩验证模型的工具链，会产生少量用量。六分钟/十二回合仅为验收脚本预算，不是产品任务限制。证据位于 `.tmp-agent-smoke/<时间>/result.json`，不提交临时文件或凭据。
