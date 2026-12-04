# 深度 1 的长窗口吞吐验收

先用同一基线 DLL 做 24 组 A/A 校准。每组四个新进程，按预定的 ABBA 或 BAAB 分配标签，每八组各有四组 ABBA 和四组 BAAB。每个进程先执行 2,048 次 `GET_VERSION` 预热，再用 32,768 次查询测量热态吞吐。两轮使用相同的应答校验与计时边界。[校准计划](calibration.json)

每组将同一标签两个热窗口的查询数与总用时分别相加，求各标签的吞吐。计算 `100 × (B / A − 1)`，取所有组的中位数。沿用上一轮的分层 bootstrap，对两种顺序分别有放回地抽取完整四进程组，重复 20,000 次，用第 5、95 百分位给出两个单侧 95% 界限。

在 A/A 校准中，取点估计到两个界限距离的较大者 `h`（百分点）。按 `24 × (h / 目标精度)²` 估计所需四进程组数，向上取整到八的倍数。报告 1 个百分点对应的估算。正式采集采用 0.8 个百分点的规划余量，至少 32 组。这个近似基于区间宽度按组数平方根缩小的假设，实际精度由正式数据确定。正式 A/B 继续使用校准的窗口长度，在载入候选库采集前提交确切组数和顺序。校准和验收各使用自己的数据。

正式 A/B 的准入规则沿用 −1% 吞吐门槛。下限达到 −1% 为通过，上限仍低于 −1% 为超过容许回退，其他情况为证据不足。按固定组数运行一次，保留每组、两种顺序、分配和往返 P99 的结果。

使用同一台 Windows 主机、.NET 11 和 USB2CANFD-S，在本目录执行下列命令。`$baseDll` 与 `$candidateDll` 分别指向上一轮的 `4db59ce` 和 `d23d2a3` 原版库。`$bins` 为首次构建调用方时使用的新目录，两个阶段共用其中的 `Queries.dll`。

```powershell
python -B ./analyze.py calibration
python -B ./analyze.py formal
# 使用新目录复测校准，再按新校准结果固定正式计划
./measure.ps1 -Plan ./calibration.json -Binaries $bins -BaseDll $baseDll -CandidateDll $candidateDll -Report ./new-calibration.zip
python -B ./analyze.py calibration --capture ./new-calibration.zip --freeze ./new-formal.json
./measure.ps1 -Plan ./new-formal.json -Binaries $bins -Report ./new-formal.zip
python -B ./analyze.py formal --plan ./new-formal.json --capture ./new-formal.zip
```
