# 所有电芯 OCV 阶段汇总设计（修正版）

## 已确认的目标
dbo.CellOcvSummary 汇总所有电芯的测试数据，BatteryCode 唯一且每码一行；不同托盘、任务和通道的电芯都写入这同一张表。每阶段保留最后一次明确保存的值，不把它当成历次重测历史表。
撤回本次误加的 CellOcvResult 汇总定义、过程和查询接口。恢复边界是本次汇总功能之前的工作区；保留此前 016 的条码当前结果、校准快照、NG 来源校验与审计逻辑，不用 Git HEAD 覆盖其他未提交的工作。
提交基线没有 CellOcvResult 定义；若现场存在同名表，迁移不得删除、重命名或改写它的数据，也不再从本功能向它写入。

## 字段（共 17 个）
BatteryCode nvarchar(100) 主键。Vol0/1/2 decimal(18,9) 为 V；Res0/1/2 decimal(18,6) 为最终内阻 mΩ；Time0/1/2 datetime2(3) 为阶段采集完成时间；K1/K2 decimal(18,9) 为 V/hour。阶段值、时间及 K 可空。
TrayCode nvarchar(100)、ChannelNo smallint 为最近一次保存的托盘和通道；CreatedAt datetime2(0)、UpdatedAt datetime2(3)、RowVersion rowversion 为维护字段。
不设置 TaskId0/1/2 或 TestResultId 关联列。

## 写入和计算
保留 TestResult 的既有条码保存行为；在相同条码应用锁和事务中额外同步 CellOcvSummary。
所有现有结果入库入口（正式、手动多轮、自动最终结果、Debug 以及实际覆盖原结果的 NG 复测）按电芯码更新对应 OCV0/1/2 阶段。自动中间轮次遵循原来的落库规则；审计型 NG 复测不改汇总。
每次普通保存只同步本批输入通道，不能因任务复用而改变未测电芯的时间。条码 trim 和 TrayCell 回退规则沿用既有保存流程。
调用端传入阶段完成时间，禁止用延迟入库时间替代；同一保存批次时间一致。
K1=(Vol1-Vol0)/(Time1-Time0 的小时数)，K2=(Vol2-Vol1)/(Time2-Time1 的小时数)；差值带符号，缺电压、缺时间或间隔 <=0 时为 NULL。小时差保留跨日和毫秒精度。
重测只更新相应阶段并重算两项 K；其他阶段保留。任何明细、汇总或复测审计失败均回滚。

## 部署和查询
新增 usp_UpsertCellOcvSummary 和 usp_GetCellOcvSummary；OcvDataService.GetCellOcvSummary 按条码参数化查询。
既有库按 014、015、016、018 顺序升级，018_cell_ocv_summary.sql 可重复执行；部署新的应用前先升级数据库。旧应用缺少阶段时间参数，数据库和应用应一起切换。
现代新库使用 001/002，SQL Server 2008 R2 新库使用根目录完整安装脚本。
不从 TestResult 回填已被覆盖的历史阶段；从上线后的新保存结果开始累积。保留已有 CellOcvResult 的历史数据，不自动迁移推测其含义。

## 验收
覆盖所有 256 通道、多电芯唯一性、OCV0/1/2、乱序阶段、跨日小时差、负 K、缺阶段/电压、零/负间隔、重复和部分通道更新、NG 覆盖/审计、来源浮点精度、查询归一化、失败回滚、并发同码保存及原有条码保存回归。
验证 SQL Server 2008 R2 脚本在当前可用引擎兼容级别 100 的安装和行为；实际 2008 R2 引擎验收另列为环境限制。
