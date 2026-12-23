# Vda5050AgvSimulator

基于 **VDA 5050 V2.0.0** 协议的 AGV 模拟器（Windows WPF 桌面程序），用于在没有真实小车的情况下模拟多台 AGV 与 RCS 调度系统联调。

主要功能：
- 通过 MQTT 收发 VDA 5050 消息：order、instantActions、state、visualization、connection、factsheet
- 多车独立线程仿真行驶与转向、地图地标与路径处理、性能监控与冻结诊断
- 内置西门子 S7 PLC 虚拟服务（HslCommunication）、DB 块协议、自动写入规则
- PLC 信号统计看板（上升沿/下降沿计数、过滤、CSV 导出），详见 `Vda5050AgvSimulator/README.txt`

## 环境要求

- Windows 10/11 x64
- Visual Studio 2022（含 .NET Framework 4.7.2 开发工具）
- NuGet 联网还原依赖包（首次打开解决方案时自动完成）

主要依赖见 `Vda5050AgvSimulator/packages.config`：HandyControl 3.5.1、HslCommunication 12.8.1、MQTTnet 4.3.7.1207、Newtonsoft.Json 13.0.4 等。

## 构建与运行

1. 用 Visual Studio 打开 `Vda5050AgvSimulator.sln`。
2. 右键解决方案 →「还原 NuGet 程序包」（旧版 `packages.config` 项目，还原后依赖会下载到 `packages/`，该目录已忽略，无需入库）。
3. 选择 `Debug` 或 `Release` / `x64`，编译并运行 `Vda5050AgvSimulator`。

## 配置说明

程序在**运行目录的 `Config/`** 下读写以下文件，缺失时会自动生成默认值：

| 文件 | 用途 |
| --- | --- |
| `mqtt.json` | MQTT 服务地址、账号密码、VDA 5050 Topic 与发布周期 |
| `agvs.json` | 模拟 AGV 车辆列表 |
| `map.json` | 地图地标与路径（支持界面导入） |
| `plcs.json` | PLC 虚拟服务与 DB 块配置 |
| `plc_auto_write_rules.json` | PLC 自动写入规则 |
| `plc_signal_statistics.json` | PLC 信号统计持久化数据 |

首次联调建议：把 `Config/mqtt.example.json` 复制为 `Config/mqtt.json`，按实际 MQTT Broker 与 RCS 的 `Manufacturer`、Topic 约定修改；其余配置文件交给程序自动生成即可。

**安全提示**：真实运行配置可能包含内网 IP、MQTT 账号与密码，已被 `.gitignore` 排除，请勿将实际 `Config/*.json` 提交到仓库；只提交 `*.example.json` 模板。源码中的默认密码已清空，运行时自行填写。

## 入库说明

本目录已整理为可直接提交到 Git 仓库的干净源码包，已移除：
- 原压缩包自带的 `.git` 历史与远端配置（原指向他人 GitHub / 内网 GitLab）
- `bin/`、`obj/`、`packages/`、IDE 缓存、编译产物与日志
- 重复的旧版目录与含明文凭据的运行配置

直接在本目录执行 `git init` 并 `git add .` 即可提交；`.gitignore` 会自动拦住后续编译产物与运行期配置。
