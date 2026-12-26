# 安装风险提示与解决办法（LittleTaoCatMiFlashTool v0.0.3Beta）

## 为什么会被报风险

本工具包有两种与生俱来的"风险特征"，任何杀毒软件/系统防护看到都会提高警惕：

1. **自签名代码签名证书**（CN=LittleTaoCatMiFlashTool）：签名校验本身有效（含时间戳），
   但它不属于任何受信任的证书颁发机构 → Windows SmartScreen 视为"未知发布者"，
   首次运行安装包时可能弹出蓝色全屏「已保护你的电脑」。这是微软信誉体系的设计，
   自签名证书无法积累信誉，只有受信任 CA 签发的证书（EV 级立即生效）才能根治。
2. **刷机/越狱类工具集合**：包内含 adb、fastboot、9008 刷写器（fh_loader/QSahara）、
   KernelSU / Magisk / APatch 内核模块与 boot 补丁脚本，且主程序做了代码混淆（防逆向）。
   这正是杀毒软件启发式的常见触发组合，可能被报「风险程序/高危」——对刷机工具而言属误报。

## 情形一：SmartScreen 蓝色警告「Windows 已保护你的电脑」

1. 点「更多信息」→「仍要运行」。
2. 运行前建议先做完整性校验（见下），确认文件未被篡改。

## 情形二：杀毒软件报毒 / 报风险 / 自动删除文件

1. 先在杀软中恢复被隔离的文件，并临时加入信任区。
2. **向厂商提交误报申诉**（通过后长期白名单，一劳永逸）：
   - 微软 Defender：https://www.microsoft.com/en-us/wdsi/filesubmission
   - 360：https://open.soft.360.cn/report.php （误报反馈，1–2 个工作日答复；
     长期白名单走 https://open.soft.360.cn 软件收录/认证）
   - 腾讯电脑管家：https://guanjia.qq.com 页面底部「申诉举报」→ 电脑软件误报申诉
   - 火绒：https://www.huorong.cn 官网或客户端内反馈
3. 申诉时可提供本说明、文件哈希和官方仓库链接。除 GitHub 服务条款要求的平台功能外，未经作者明确的书面许可，请勿向其他网站或平台上传源码、安装包或衍生发布内容。

## 一次性导入发布者证书（可选）

双击发布目录里的 `cert.cer` → 「安装证书」→ 存储位置选「当前用户」→
「将所有的证书都放入下列存储」→ 浏览选「受信任的人」→ 完成。

效果：右键属性 → 数字签名详细信息能正确显示发布者名称。
**注意**：这一步不会消除 SmartScreen 的首次运行警告——那个警告由微软云端信誉决定，
与本地是否信任证书无关。

## 完整性校验

```
certutil -hashfile LittleTaoCatMiFlashTool_Setup_v0.0.3Beta.exe SHA256
certutil -hashfile LittleTaoCatMiFlashTool_Portable_v0.0.3Beta.zip SHA256
```

输出与 `SHA256SUMS.txt` 中对应行一致 = 文件未篡改、为原始发布。
