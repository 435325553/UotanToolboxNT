# 3.7.5

## 修复：更新检查误报

- **原因**：原实现请求官方接口 `POST https://toolbox.uotan.cn/api/list`，取到 `release_version`（当时为 3.7.2）后只做字符串比较 `release_version != CurrentVersion`，**不比较版本号大小**。本地版本被改成 3.7.4 后，`"3.7.2" != "3.7.4"` 成立，于是弹「新版本可用 V3.7.2」，版本号比本地还低。
- **改法**：
  - 更新源改为本项目自己的 GitHub Release：`GET https://api.github.com/repos/435325553/UotanToolboxNT/releases/latest`（带 UA 头，20 秒超时）。
  - 取 `tag_name` 与本地 `Global.currentVersion` 做**真正的版本比较**（`Version.TryParse`，兼容 `v3.7.5`、`3.8.0-beta1` 这类写法），只有远端严格大于本地才提示更新，否则提示「已是最新版本」。
  - 弹窗正文显示远端版本号 + Release 说明；「前往更新」直接打开该 Release 页面，不再跳到官方站点。
  - 网络/接口异常统一捕获并弹错误对话框（原来只捕获 `HttpRequestException`，JSON 解析失败会静默吞掉）。

## 版本

- `AssemblyVersion` / `FileVersion` / `Version` / `Global.currentVersion`：3.7.4 → 3.7.5

## 说明

- 更新检查走 GitHub 公开 API，未认证请求有每小时 60 次限制，个人使用足够。
- 上游官方最新正式版仍是 3.7.2（beta 3.8.0），本项目版本号只用于自己的 Release 通道。
