Smart Track V2 — 相机图片 FTP 接收服务

作用
  让 SICK 相机（Nova → Communication → Image Collection，FTP 模式）把每张图片发到本机专用文件夹，
  Smart Track 的 Console 按图片编号（Img）与扫描结果配对显示。图片只显示、不保存，显示后删除；
  另有计划任务每 15 分钟删除超过 60 分钟的图片，Smart Track 没开时也不会堆满硬盘。

设置（一次）
  1. 双击 Setup-CameraFtp.cmd（会请求管理员权限）→ 输入 YES。
  2. 窗口最后会显示相机要填的内容，其中 FTP 密码只显示一次，请当场抄到相机里。
  3. 相机 Nova（需工厂同意后再保存）：
       Image Collection：Collection mode = FTP，FTP server IP = 本机 IP，端口 21，账号 / 密码，
                          File type = PNG，Output folder = 留空，Filename = nova_im_{{ImageNumber}}
       Result String 末尾：…;Count=\result(...);Img=\ImageNumber()\n   （Img 必须在 \n 之前）
  4. 完成接收工具设置后，重新打开 Smart Track。正式版启动器会自动启用图片预览和 ImageNumber 配对，无需手动填写启动配置。
     脚本把图片文件夹记录在 C:\ProgramData\SmartTrackV2\camera-image-folder.txt，启动器按这个记录使用；
     没有记录时使用 C:\SmartTrackImages。

图片放到其他磁盘（例如 C 盘空间不足）
  管理员 PowerShell：Setup-CameraFtp.ps1 -Root D:\SmartTrackImages
  已有的账号和密码不变，相机不用改。FTP 站点、权限、定时清理会改到新文件夹。
  之后重新打开 Smart Track 即可。旧的 C:\SmartTrackImages 可以手动删除。

安全
  - 专用 Windows 账号 smarttrack_ftp（非管理员），只能读写图片文件夹（默认 C:\SmartTrackImages）。
  - FTP 只允许相机 IP 192.168.3.100 连接（站点 IP 限制 + 防火墙）。
  - FTP 本身不加密，只适合工厂内部局域网。

撤销
  管理员 PowerShell：Setup-CameraFtp.ps1 -Remove            （保留文件夹）
                     Setup-CameraFtp.ps1 -Remove -RemoveFolder（连文件夹一起删除）

参数
  -CameraIp 192.168.3.100   -Root C:\SmartTrackImages   -FtpUser smarttrack_ftp   -ResetPassword

如果系统没有 IIS FTP 功能
  脚本会提示。可改用 FileZilla Server：同样建专用账号、只授权该文件夹、只允许相机 IP、
  被动端口 50100-50110，并在防火墙放行相机 IP。
