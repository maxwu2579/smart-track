# Smart Track USB 相机读码（vision）

> 分支 `feature/usb-camera`，开发中，不是发布版本。SICK 完成版见标签 `v0.11.41-nl`。

用普通 USB 相机（或工业相机）代替 SICK 智能相机：电脑拍照、读标签上的数字，结果按 **SICK 的格式**通过 TCP 发给 Smart Track。
Smart Track 不用改：Settings › Camera 选 SICK TCP，地址 `127.0.0.1`，端口 `2111`。

```
相机 → 找二维码（只定位，不读内容）→ 按二维码把数字那一行切出来、转正 → OCR 读数字 → 检查 → TCP 发给 Smart Track
```

## 发给 Smart Track 的结果

| 情况 | 发出的行 |
|---|---|
| 读到 | `OCR=417017;Score=99.75;Count=6;Img=12` |
| 读不到（没找到二维码、没读到字、有非数字字符） | `OCR=;Score=0;Count=0;Img=12` |

- 不猜：有一个字符不是数字就当读不到，不会发一个可能错的号码。
- `Score` = 识别置信度 × 100。分数低但字符合法时照发，由 Smart Track 的 Minimum Score 判 LOW_SCORE。
- `Count` = 位数，位数要求由 Smart Track 产品设置判断（COUNT_TOO_SHORT），号码可以不是 6 位。
- `Img` = 图片编号；加 `--image-folder` 时，先发结果，再把图片存为 `usb_im_<编号>.jpg`（先写临时文件再改名，不会被读到一半），Smart Track 的图片配对（按编号；安装版启动器设为最多等 8 秒）直接可用。单独放进文件夹、没有同编号结果的图片不会显示。

## 环境

```powershell
cd C:\Dev\SmartTrackV2\vision
python -m venv --system-site-packages .venv
.venv\Scripts\python.exe -m pip install -r requirements-dev.txt
.venv\Scripts\python.exe -m pytest
```

## 使用

```powershell
# 1. 教一次：样张里数字那一行的位置（x y 宽 高，像素），数字要是正的
.venv\Scripts\python.exe -m smarttrack_vision teach 样张.jpg --box 448 925 170 53 --out layout.json
#    检查 layout.preview.png 里切出来的是不是那一行数字

# 2. 测照片：文件夹里的照片用正确号码命名（417017.jpg、417017_反光.jpg），出识别率和 bench_report.csv
.venv\Scripts\python.exe -m smarttrack_vision bench 照片文件夹 --layout layout.json

# 3. 当相机用：照片文件夹假装相机（每秒 3 张），或笔记本摄像头（只适合桌面测试）
.venv\Scripts\python.exe -m smarttrack_vision serve --layout layout.json --folder 照片文件夹 --per-second 3 --repeat
.venv\Scripts\python.exe -m smarttrack_vision serve --layout layout.json --webcam 0
```

相机固定、每张标签位置都一样时，`teach` 加 `--fixed`，直接按图片里的固定位置切，不找二维码。

## 触发模式（产线用）：一个瓶子一个结果

PLC 用一个 D 点数瓶子（瓶子计数，每停一个瓶子加 1）。Smart Track 本来就通过 MX Component 连着 PLC，在 Settings › Machine link 填上这个 D 点（Bottle counter），它就每 10 毫秒读一次；计数每加 1，就在相机连接上发一行：

```
TRIGGER;Seq=<编号>
```

本程序**每一行触发只回一行结果**，带同一个 `Seq`：

```
OCR=417017;Score=99.75;Count=6;Img=12;Seq=57
OCR=;Score=0;Count=0;Img=13;Seq=58        ← 没拍到、没有标签或读不出：读不到，要剔除
```

- 每个停下的瓶子都有一个结果，同一个瓶子不会读两次（不会变成 DUPLICATE）。
- 要剔除时，如果在 Machine link 填了瓶子编号 D 点（Bottle number，例如 D201），Smart Track 先把这个瓶子的计数值写进 D201，再写剔除点。PLC 按编号剔对应的瓶子，结果晚到也不会剔错。编号写不进去就不剔除，并在 Reject 警告里显示。
- 拍照按时间选图：摄像头一直在出图，程序记住最近约 3 秒的图和到达时间，触发后用"触发时刻 + `--latency-ms`"之后到达的第一张。上一个瓶子还在识别时，下一个瓶子的图也不会拍晚。
- 在 `--window-ms`（默认 150 毫秒）内没有图到达，就是读不到，不会拿瓶子已经开走时的图。
- 本程序是 64 位 Python，电脑上的 MX Component 是 32 位，所以不直接读 PLC，由 Smart Track 转发触发。
- Smart Track 那边：规定时间（Camera answer time，默认 500 毫秒）内没收到这个 Seq 的结果，就当读不到（NO_READ）并剔除；之后才到的结果不算扫描，只记一条故障。计数一次加了 2 以上，说明有瓶子没拍到，记故障并写明几个。

```bat
:: 识别程序（触发模式）
.venv\Scripts\python.exe -m smarttrack_vision serve --layout layout.json --webcam 0 --trigger command --latency-ms 60
:: 测试：代替 Smart Track 每秒发 3 个触发，检查每个触发都有一个 Seq 对得上的回答
.venv\Scripts\python.exe -m smarttrack_vision trigger --count 30 --per-second 3
```

`--latency-ms` 是摄像头从拍下到图片到达电脑的延迟，每个型号不同，要在贴标机上实测后设定。

## 装在 Smart Track 里（自动启动）

安装包里带着打包好的本程序（`vision\SmartTrack.Vision\SmartTrack.Vision.exe`，自带运行环境，不用另装 Python）。在 Smart Track 的 **Settings › Camera › USB camera reader (this PC)**：

1. 勾选 "Start the USB camera reader with Smart Track"。
2. 填摄像头编号（0 是 Windows 找到的第一个）、摄像头延迟（毫秒，等于 `--latency-ms`）。
3. 选标签位置文件（用 `teach` 做的 layout.json）。
4. 按 "Save and restart reader"。

条件：上面 Camera result link 的 IP 要填 127.0.0.1（端口随意，例如 2111），Settings › Machine link 要填瓶子计数 D 点。条件不够时状态行会说明原因，程序不会启动。

Smart Track 打开时就把本程序带起来；程序自己停了，Smart Track 会隔 1 秒到 30 秒重新启动它；Smart Track 关掉（包括异常退出）时它也一起结束。程序的输出在状态文件夹的 `logs\vision-reader.log`。设定了 Camera 的图片预览文件夹（按 Img 编号配对）时，照片也自动存进去。

`SmartTrack.Vision.exe selfcheck` 只载入识别模型一次，用来检查安装是否完整。

## 计时记录

触发模式下，每个瓶子在状态文件夹的 `timing\bottle-timing-年月日.csv` 记一行（Excel 可开）：编号、计数值、结果、相机有没有回答、读计数用时、相机回答用时、从结果到写完剔除用时、从计数到写完剔除的总时间。只有数字，没有条码。Camera 状态行也会显示最近 100 个瓶子的总时间中位数和最慢值。

## 还没做

- 工业相机取图（硬件触发、短曝光）——选好相机后加一个取图来源，其他部分不变。
- 在贴标机上实测：读一次计数要几毫秒、摄像头延迟（`--latency-ms`）、从计数到剔除的总时间（看计时记录）。
