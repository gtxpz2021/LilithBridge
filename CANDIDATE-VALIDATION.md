本候选（0.4.6 / dc655013）在版本常量改为 0.4.6 之后，用同一份编译产物通过了 `Verify-All.ps1`：Release 0 错误、`eval.dll` 134 项、`FreezeCarryTests` 262 项、`DedupVerify`、`PerfBench`、`test_optional_recall_fixture` 3 项、静态清洁检查。产品 DLL SHA-256 为 `dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef`。

`BugFixTests`（204）、`test_tts_worker.py`（18）、`test_stt_worker.py`（11）和语义几何 / 黄金对照的全绿记录属于版本号修改前的业务提交 `9c658f4`，没有在这枚 DLL 上重跑。安装器 `.30`（`0.1.4.30-v0.4.6.release.1`）只做了静态身份核对与编译，没有运行安装、升级或实机验收。语音 worker 仍是 SHA-256 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`。
