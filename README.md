# MTimer

MTimer 是 .NET 8 WPF 桌面计时器。默认显示置顶、可拖动的 256×118 小窗。
使用上下箭头切换中台任务，开始和停止计时，勾选完成任务，地球按钮打开中台规划网页。
任务名称可直接编辑以记录临时任务。右键菜单提供立即同步和关闭。

## 中台配置与计时

首次运行会在本机 LocalApplicationData 下的 `MCodexCore/MTimer/platform-config.json`
创建配置，默认地址来自项目内嵌的 `platform-config.json`。
需要更换地址时直接编辑本机 JSON，重启 MTimer 后生效。

```json
{
  "platformUrl": "https://minenas.tail40e1c4.ts.net/platform/"
}
```

计时检查点和待上传记录保存在同目录的 `compact-timer.json`。停止计时后先保存记录，
网络恢复后重试上传。异常退出后按最后检查点恢复记录。记录使用稳定 ID，允许重复上传。
若待上传记录所属地址与新配置不一致，程序暂停同步并保留记录。请核对配置后再重启。
本机配置和计时数据不应提交到 Git。

计时器通过中台的规划和计时接口工作。旧版独立 Docker 同步服务、协议项目及部署脚本已移除。
此前部署的服务和数据库不会由 MTimer 自动删除。

## 本地历史窗口

`MainWindow` 保留原完整窗口和本地历史数据功能，用于历史数据兼容及隔离验证。
其本地文件为 `minute_count.txt`、`daily_plans.json` 和 `long_tasks.json`。
原有长期任务字段迁移、子项目、题号状态、任务排序及凌晨 4 点业务日期规则继续保留。
完整窗口不再连接旧同步服务。

## 构建与验证

```powershell
dotnet build MWPFProject_Timer.sln
dotnet run --project MWPFProject_Timer -- --verify-compact TEMP_DIRECTORY --output PNG_PATH
```

小窗验证使用独立临时目录，在进程内渲染 PNG，不联网，也不操作已启动的计时器。
完整窗口可使用 `--verify-ui <Calendar|LongTermTasks|Statistics|TaskReorder|StartupPlacement> --data-root <临时目录> --output <PNG路径>` 验证。
