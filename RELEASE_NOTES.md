# EFF Mod Manager v0.2.9

- Supports weapon retargeting for Format 3 compact assembly (`assembly_version=1`), including shared `lod.path` updates and preserving immutable original source bindings on compact Physics declarations.

Requires Windows x64 and .NET 9 Desktop Runtime. Existing settings and Mods are preserved.

# EFF Mod Manager v0.2.8

- Coordinates Endfield index checks, imports, and content rebinding with AnimeStudio through the shared workspace lock.
- Releases the named mutex while waiting on older lock-file clients, preventing queued index operations from blocking indefinitely.

Requires Windows x64 and .NET 9 Desktop Runtime. Existing settings and Mods are preserved.

# EFF Mod Manager v0.2.3

- 新增 Mod 列表刷新和打开 Mods 目录操作，刷新后保留当前选择并更新安装状态。
- 修复列表过滤和重新扫描后选中项与详情不同步的问题。
- Manager 自更新缓存优先存放到非系统盘资源目录或游戏目录，避免占用 Windows 系统盘。
- 安装、迁移和修复使用游戏目录中的暂存位置；资源目录设置会检查系统盘路径。
- 本地完成回归和 Windows x64 打包，再上传和核验 Release。

需要 Windows x64 与 .NET 9 Desktop Runtime。保留现有设置与 Mods。
