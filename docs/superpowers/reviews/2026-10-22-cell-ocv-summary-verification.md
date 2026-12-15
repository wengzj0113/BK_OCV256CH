# 所有电芯 OCV 汇总交付验证记录

日期：2026-10-22（Asia/Shanghai）。

## 实现范围
- 全部电芯写入同一 dbo.CellOcvSummary，BatteryCode 主键，一码一行；17 列，无 TaskId0/1/2。
- OCV0/1/2 分别写 Vol、最终内阻 Res 和阶段采集完成时间 Time；数据库按小时差计算带符号的 K1/K2（V/hour）。
- 缺阶段、电压或时间，及非正时间间隔，对应 K 为 NULL；重测更新本阶段并重算 K。
- 恢复边界为本功能加入前的工作区（016），保留原有条码覆盖、校准、NG 来源、幂等和审计行为。已将两个保存过程去掉新加的时间参数、校验与汇总调用后，同 016 过程正文作空白归一化比较，两者均完全一致。
- 本次误加的 CellOcvResult 建表、写入与查询定义已从交付代码撤回。018 不删除或改写现场可能已有的同名表或历史数据。
- 汇总只同步本批实际保存的通道；NG 仅在实际覆盖时同步。明细和汇总在同一锁、同一事务内完成。
- 新增 OcvDataService.GetCellOcvSummary；主页面和手动多轮保存均显式提供阶段完成时间。

## 验证环境
SQL Server LocalDB 15.0.4153.1（SQL Server 2019 Express）。
XL-OCV-KSummary-Verify：现代 001/002 基线，兼容级别 150。
XL-OCV-KSummary-Modern：根目录 SQL Server 2008 R2 完整脚本安装，兼容级别 100。
完整脚本验证副本仅修改 CREATE DATABASE 的 MDF/LDF 文件路径，以避开 LocalDB 默认路径冲突；其余 SQL 保持交付脚本原文。安装成功。
此验证不代表已在实际 SQL Server 2008 R2 引擎执行；未连接现场生产数据库或进行硬件联机测试。

## 已通过的检查（进程退出码均为 0）
1. 完整 SQL Server 2008 R2 安装脚本：建表、过程编译和最终健康检查。
2. 001_create_ocv_data_schema.sql 与 002_create_core_procedures.sql：现代结构、过程安装及重运行。
3. 018_cell_ocv_summary.sql：两实例均可重复部署，保留汇总数据。
4. 003_database_verification_cases.sql：现代库综合验证通过。修正验证夹具 NextRetryAt 的秒精度舍入导致的偶发失败，仅将测试行明确设为到期，未改上传队列产品逻辑。
5. 017_verify_barcode_result_upsert_rollback.sql：两实例的条码唯一当前结果、归一化、交换通道、跨任务/托盘/阶段/模式、NG 覆盖、审计和异常回滚均通过；原测试调用补传阶段时间。
6. 019_verify_cell_ocv_summary_rollback.sql：两实例均通过 256 电芯汇总、字段主键、无任务字段、三阶段累计、乱序到达、26 小时跨日、跨午夜毫秒时间、负 K、零/负间隔、缺值、重复/部分保存、查询 trim/空值/未知码、NG 覆盖和审计。
7. 019 的汇总故障注入：普通保存及 NG 覆盖均撤回全部明细、汇总、审计和夹具对象。
8. tools/Test-CellOcvSummaryConcurrency.ps1：两实例均验证两个连接同时保存同码不同阶段时等待事务锁，最后一行保留两阶段数据及正确 K；夹具清理完毕。
9. 全主程序 .NET Framework MSBuild：
   MSBuild.exe MP-60A-RV-64Mem.vbproj /t:Build /p:Configuration=Debug /p:Platform=x86 /m:1 /v:minimal
   输出 bin/Debug/XL_OCV_256CH.exe，编译成功。
10. 运行后的新汇总表恰为 17 列；验证条码没有残留。生产 SQL/VB 文件中无新增 CellOcvResult 引用、TaskId0/1/2 字段或旧查询接口。
11. git diff --check 无空白错误。

## 部署顺序
已有库先完成 014/015/016，再执行 018_cell_ocv_summary.sql，随后同步部署新应用。
新建现代库使用 001/002；SQL Server 2008 R2 新库使用根目录完整脚本。
019 与并发测试仅用于一次性验证库。
不尝试从已经跨阶段覆盖的 TestResult 推断历史 OCV 值；新表从新保存结果开始累积。
