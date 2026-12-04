# 深度 1 的长窗口吞吐验收

**深度 1 的 `UsbReadSession` 通过了 −1% 吞吐门槛。** 96 个四进程组的吞吐差中位数为 **−0.188%**，单侧 95% 下限 **−0.351%**，单侧 95% 上限 **+0.499%**。正式采集前已在 `771f0dc` 固定窗口长度、组数与顺序。96/96 组都减少了托管分配，组内差值中位数为 **−160.17 B/查询**。往返 P99 的组内差值中位数为 **+0.825 µs**，51/96 组候选较高。[正式计划](formal.json) · [原始窗口](formal.zip) · [复算脚本](analyze.py)

| 运行顺序 | 四进程组数 | 候选吞吐差中位数 | 候选吞吐更高 / 更低 |
|---|---:|---:|---:|
| ABBA | 48 | −0.330% | 19 / 29 |
| BAAB | 48 | +0.211% | 25 / 23 |
| 全部 | 96 | −0.188% | 44 / 52 |

2026-12-04，Windows x64、.NET SDK 11.0.100、DM-USB2CANFD-S（AUS 2.0.3）。A 为基线 `4db59ce`，B 为候选 `d23d2a3`，库哈希逐窗核对。384 个进程共 768 个冷、热窗口，校验 13,369,344 次 `GET_VERSION` 应答。正式热窗口中位数为 2.429 秒。P99 的组内差值取同一版本两个热窗口 P99 的平均再相减。归档包含采集所用计划与逐窗 JSONL。[测量脚本](measure.ps1)

## 校准与组数估算

先用同一基线 DLL 做 24 组 A/A 校准。每组四个新进程，按预定的 ABBA 或 BAAB 分配标签，每八组各有四组 ABBA 和四组 BAAB。每个进程先执行 2,048 次 `GET_VERSION` 预热，再用 32,768 次查询测量热态吞吐。两轮使用相同的应答校验与计时边界。[校准计划](calibration.json)

每组将同一标签两个热窗口的查询数与总用时分别相加，求各标签的吞吐。计算 `100 × (B / A − 1)`，取所有组的中位数。沿用上一轮的分层 bootstrap，对两种顺序分别有放回地抽取完整四进程组，重复 20,000 次，用第 5、95 百分位给出两个单侧 95% 界限。

在 A/A 校准中，取点估计到两个界限距离的较大者 `h`（百分点）。按 `24 × (h / 目标精度)²` 估计所需四进程组数，向上取整到八的倍数。报告 1 个百分点对应的估算。正式采集采用 0.8 个百分点的规划余量，至少 32 组。这个近似基于区间宽度按组数平方根缩小的假设，实际精度由正式数据确定。正式 A/B 继续使用校准的窗口长度，在载入候选库采集前提交确切组数和顺序。校准和验收各使用自己的数据。

正式 A/B 的准入规则沿用 −1% 吞吐门槛。下限达到 −1% 为通过，上限仍低于 −1% 为超过容许回退，其他情况为证据不足。按固定组数运行一次，保留每组、两种顺序、分配和往返 P99 的结果。

校准共校验 3,342,336 个应答。热窗口中位数由旧 A/A 的 0.158 秒增至 2.465 秒。旧 A/A 事后套用 ABBA / BAAB 标签得到 +0.21% 的点估计，下限 −2.93%。本次预定的 24 组 A/A 吞吐差为 +0.73%，单侧 95% 下限为 −0.42%，上限为 +2.26%。点估计到界限的最大距离为 1.54 个百分点，按预定方法估算，达到 1 个百分点精度需要约 64 组。采用 0.8 个百分点的规划目标后，正式计划固定为 96 组，每进程热窗口 32,768 次查询。校准得到的估算取决于这块板和本次主机负载。[A/A 原始记录](calibration.zip) · [正式采集前固定的计划](formal.json)

## 复算与采集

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
