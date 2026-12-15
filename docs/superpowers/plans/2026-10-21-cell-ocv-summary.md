# 所有电芯 OCV 汇总实施计划（修正版）

目标：恢复误加的 CellOcvResult 汇总操作，将所有电芯的数据累计到独立的 dbo.CellOcvSummary；不添加 TaskId0/1/2。依据同日设计文档执行。

1. 撤回本次 CellOcvResult 的建表、阶段写入和读取接口，保留 016 原有条码当前结果、复测与审计行为；不整文件回退其他已有改动。
2. 001、018 和 SQL Server 2008 R2 完整脚本创建一致的 CellOcvSummary（17 列）；018 只新增新表，不改现场可能已有的 CellOcvResult。
3. 002、018 和完整脚本在原保存事务里写入汇总；只处理实际入参通道；阶段覆盖重算 K1/K2。NG 覆盖同步，审计只追加原审计表。
4. OcvDataService、frmTest 和 ManualTestData 显式传入阶段完成时间；新查询接口名称改为 GetCellOcvSummary。
5. 更新 003 和 017 验证入口以传入必需的阶段时间；019 验证汇总字段、所有 256 电芯、乱序/跨日/部分保存、K 边界、NG、查询和失败回滚。
6. 分别验证 001/002、完整安装脚本、重复 018 迁移；运行 017 原有条码回归和 019 汇总验证，验证两连接并发保存。
7. 完整 .NET Framework MSBuild 编译主程序；核对新表 17 列无 TaskId0/1/2，无新增 CellOcvResult 写路径，检查差异空白。
8. 记录执行环境、验证结果和部署顺序。代码及脚本交付，不对现场业务库执行测试夹具。

实施状态：以上 1–8 项已完成。验收证据见 ../reviews/2026-10-22-cell-ocv-summary-verification.md。
