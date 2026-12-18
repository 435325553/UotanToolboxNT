# 3.7.4（基于 3.7.3 修改版继续累积）

## 新增：应用管理支持多选与批量操作

- **多选**：应用列表每行的单选按钮改为复选框，可以同时勾选多个应用；工具条新增「全选」复选框与「已选 N 项」计数，全选/取消会自动与列表状态同步（搜索过滤后再勾选也不会串）。
- **批量导出**：勾选多个应用后点「批量导出」，选择目标文件夹，按应用名建立子目录，逐个 `pm path` + `adb pull` 拉取安装包（split APK 一并导出），完成后提示「成功 x 个，失败 y 个」。
- **批量安装**：点「批量安装」一次选择多个 `.apk` / `.hap`，复用原有安装流程逐个安装（Android 走 `adb install -r`，OpenHarmony 走 `hdc install`），每个包单独提示结果，多包时额外给出「成功 x 个，失败 y 个」汇总。
- 新增文案：`Appmgr_SelectAll`、`Appmgr_SelectedCount`、`Appmgr_BatchExport`、`Appmgr_BatchInstall`、`Appmgr_SelectApkFiles`、`Appmgr_BatchExportResult`、`Appmgr_BatchInstallResult`（中英双份 + `Resources.Designer.cs`）。

## 界面

- 应用列表卡片高度 510 → 540，工具条拆成两行：第一行「获取应用列表 / 搜索 / 显示系统应用」，第二行「全选 + 已选计数 / 批量导出 / 批量安装」。

## 版本

- `AssemblyVersion` / `FileVersion` / `Version` / `Global.currentVersion`：3.7.3 → 3.7.4

## 说明

- 批量导出仅支持 Android（OpenHarmony 应用为 `.hap`，导出逻辑另行实现）。
- 批量安装复用了单包安装流程，安装失败时仍逐包弹窗给出 hdc/adb 原始输出。
