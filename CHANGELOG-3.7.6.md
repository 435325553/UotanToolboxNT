# 3.7.6

## 修复：启动后仍弹出「新版本可用」提示

- **原因**：项目里有两套更新检查，3.7.5 只改了设置页的「检查更新」按钮，漏了 **主页启动时自动检查** 那一套（`Features/Home/HomeViewModel.cs` 构造时 `_ = CheckForUpdate()`）。它仍然请求官方 `https://toolbox.uotan.cn/api/list`，并且同样只做字符串比较 `release_version != CurrentVersion`，于是启动就弹右下角 toast「发现新版本，建议尽快更新哦！」。
- **改法**：
  - 新增 `Common/UpdateChecker.cs`，把「取本项目 GitHub Release 最新版 + 真实版本比较」抽成公共实现（`GET /repos/435325553/UotanToolboxNT/releases/latest`，带 UA、20 秒超时，`Version.TryParse` 比较，只有远端严格大于本地才算新版本）。
  - `HomeViewModel.CheckForUpdate()` 与 `SettingsViewModel.GetUpdate()` 全部改为调用 `UpdateChecker`，不再请求官方接口；「前往更新 / 查看更新」打开对应 Release 页面。
  - 启动时的自动检查保持静默：网络异常、GitHub 限流等一律忽略，不打扰用户。
  - 顺手去掉了 3.7.5 里 `SettingsViewModel` 内重复的私有版本比较方法。

## 版本

- `AssemblyVersion` / `FileVersion` / `Version` / `Global.currentVersion`：3.7.5 → 3.7.6

## 说明

- 两处检查口径现在一致：远端的 `tag_name` 大于本地 `currentVersion` 才提示。
- GitHub 公开 API 未认证请求每小时 60 次，启动检查 + 手动检查远低于这个量。
