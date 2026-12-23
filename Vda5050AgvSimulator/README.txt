PLC 信号统计看板 — 安装说明

替换（原项目同名文件）：
  Views/PlcConfigWindow.xaml
  Views/PlcConfigWindow.xaml.cs
  Services/Plc/Rcs4SiemensS7Server.cs
  Services/Plc/PlcVirtualServerService.cs
新增：
  Views/PlcSignalStatisticsWindow.xaml
  Views/PlcSignalStatisticsWindow.xaml.cs
  Services/Plc/PlcSignalStatisticsService.cs

保留其他文件；无需改 AGV 模块。使用原项目的 Newtonsoft.Json 和 HslCommunication。
如果是非 SDK 风格的 csproj，必须通过 Rider/Visual Studio 将新文件加入项目，
确保 XAML Build Action=Page，两个新增 .cs Build Action=Compile。
本次未收到 csproj，无法确认是否自动纳入文件，也未在 Windows WPF 工程编译运行。

功能口径：
- 全局六卡片：监控 PLC/DB 块（当前运行且注册了 Bool 点位），四类信号（全部历史和当前的累计上升沿）。
- 工站统计、信号汇总、触发排行；过滤 PLC/DB/信号、搜索、置顶、清零、CSV、节拍及下降沿。
- 已停止的设备历史保留，当前值显示为 —；勾选“仅运行中”可隐藏。
- 心跳默认隐藏但仍在后台统计；可勾选“显示心跳”。
- 按 PLC ID / DB号 / 字节偏移 / 位偏移区分信号；同一物理位只计一次。更改 ID 或复用同一地址时需注意旧统计归属。
- 使用共享协议和 DB 自定义启用的 Bool 协议项，PLC 启动或重载时注册；修改协议点位后重新加载该 PLC。
- S7 外部位写入/字节写入、PLC 自动规则、手动写入、运行期间复位均统计实际边沿；初始化及恢复内存不计数。
- AGV 到位次数是到位信号 0→1 次数，不等同于去重车辆数量；持续为 1 不重复计数。
- 关闭窗口不影响后台统计，10 秒合并保存到 Config/plc_signal_statistics.json，带 .bak；正常退出尝试保存。强制结束进程可能丢失最近一个保存周期的数据。
- 筛选等显示配置保存于 LocalApplicationData/Vda5050AgvSimulator/plc_signal_statistics_view.json。
- 清零只清除统计数据，不写 PLC。CSV 导出当前筛选后的全部点位明细。
- 统计通过已有写入路径接入；若项目中有未提供的代码直接调用底层 HSL Write，应统一接入 WriteTracked，避免漏计。

建议验证（先在本地仿真环境）：
1. 启动 PLC101，打开信号统计看板，清零 DB101 的 AGV 到位点。
2. 确认 DB101.DBX0.7 初始为 0（若为 1，先写 0，再清零）。
3. 依次写 1、1、0、1，预期上升沿 2、下降沿 1。
4. 用整字节写入改变第 7 位，再验证计数。写失败、同值重复写不能增加次数。
5. 关闭看板后继续写，再打开确认仍记录；重载 PLC，确认恢复内存没有额外计数。
6. 正常退出软件后再次打开，确认历史记录仍存在。
