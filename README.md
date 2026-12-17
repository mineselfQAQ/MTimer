# MTimer

MTimer 是 .NET 8 WPF 桌面计时器。默认显示置顶、可拖动的 256×118 小窗。
默认显示“自由学习”。用上下箭头切换自由学习和当天的中台任务（凌晨 4 点切日）。
点击小窗右上角状态灯左侧的 `+` 打开长期目标列表。列表一次完整显示四项，更多目标可以滚动查看。选中目标后，有效计时上传时会关联当天已有的同目标任务，或随第一笔计时创建该任务。
任务名称可直接编辑以记录临时投入。开始和停止按钮控制计时，勾选完成当天任务，地球按钮打开中台规划网页。右键菜单提供立即同步和关闭。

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
小窗启动时立即同步，运行期间约每 10 秒检查一次。单个请求最多等待 15 秒，
上一轮仍在执行时会跳过本轮触发。后台同步偶发失败时继续使用缓存并自动重试，
连续 3 轮失败才显示红色「同步异常」，同步恢复后自动清除。
有待上传记录时状态行显示实际数量。本地保存失败或配置异常立即提示，
悬停状态行或右上角指示灯可查看说明。
跨凌晨 4 点的目标计时按发生时的业务日分段，离线补传会保留这些日期。
若待上传记录所属地址与新配置不一致，程序暂停同步并保留记录。请核对配置后再重启。
本机配置和计时数据不应提交到 Git。

### 本机诊断日志

小窗的运行诊断写入 `%LOCALAPPDATA%\MCodexCore\MTimer\logs\diagnostics.jsonl`，
可用文本编辑器或 PowerShell 的 `Get-Content` 查看。日志记录关键失败的 UTC 时间、
阶段、原因和后续处理。同步事件还记录可用的 HTTP 状态、失败轮数和待上传数量。
首次同步失败即留痕，第 3 次失败和恢复也会单独记录。同类错误限频，两个日志文件
各最多 2 MiB，合计最多 4 MiB，上一份文件后缀为 `.1`。诊断日志留在本机，不上传中台。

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

小窗验证使用独立临时目录，在进程内渲染默认、长期目标下拉、当天任务及同步状态的 PNG。
同步场景用模拟响应验证首次失败、连续失败、有待上传记录及恢复，其他场景检查跨日拆分、
异常恢复和旧队列读取。验证不联网，也不操作已启动的计时器。
验证过程还会读取临时数据目录内产生的 JSONL 记录，检查首次超时、HTTP 拒绝、
本地保存失败和恢复，以及限频、轮转和日志不可写时的业务行为。
完整窗口可使用 `--verify-ui <Calendar|LongTermTasks|Statistics|TaskReorder|StartupPlacement> --data-root <临时目录> --output <PNG路径>` 验证。
