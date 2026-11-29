# RD DetRender

给 [Rhythm Doctor](https://rhythmdr.com/) 关卡编辑器加一个 **Deterministic Render** 菜单项：一键把整关
按固定步长逐帧渲染成 MP4，画面与音效严格按拍点对齐。用于做关卡预览、宣传片、逐帧校对。

**MP4 是唯一产物。**

- 画面：`captureFramerate` 锁步 + 合成时钟（`dspTime` / `realtimeSinceStartup` / `deltaTime` 全部重定向），
  所以 0.25 倍速渲染出来的每一帧都是确定的那一帧，不会因为机器卡顿漂移。
- 音频：从引擎的 `AudioManager` 播放入口逐个记录 cue，渲完之后用 ffmpeg 按帧号重新混音
  （而不是录屏抓音轨）。节拍器会被过滤，hold 类循环样本按真实 hold 区间截取。
- 面板：独立竖屏桌面程序 **DetRender Studio**（Compose Multiplatform + Miuix），通过
  `127.0.0.1:51789` 和 mod 通信。

> 非官方 mod，与 7th Beat Games 无关。请只用于自己的关卡素材。

---

## 安装

> 仓库 slug 目前是占位符 `OWNER/rd-detrender`。建好 GitHub 仓库后，把 README 与两个安装脚本里的
> `OWNER` 全部替换成你的账号（`grep -rl OWNER . | xargs sed -i 's/OWNER/你的账号/g'`）。

### Windows（PowerShell）

```powershell
irm https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.ps1 | iex
```

装到非默认路径、或者想换面板：

```powershell
# 指定游戏目录
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.ps1))) -GameDir "D:\Steam\steamapps\common\Rhythm Doctor"

# 用 jpackage 面板（带裁剪 JRE，111 MB）而不是 GraalVM native 面板（254 MB，启动更快）
... -Jvm
```

脚本会自己找 Steam 库、下载 release 包、解压合并、并把渲染器注册进 Unity。

### macOS / Linux（bash）

```sh
curl -fsSL https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.sh | sh
```

```sh
# 指定游戏目录 / 离线包
sh install.sh --game-dir "/path/to/Rhythm Doctor"
sh install.sh --from-zip ./RDDetRender-1.2.0-jvm.zip
```

需要 **Java 21+** 和 **ffmpeg**：

```sh
# macOS
brew install openjdk@21 ffmpeg
# Debian / Ubuntu
sudo apt install openjdk-21-jdk ffmpeg
# Fedora
sudo dnf install java-21-openjdk ffmpeg
```

启动方式（BepInEx 在 Linux/macOS 上要靠启动脚本注入）：

```sh
# Linux
"<游戏目录>/run_bepinex.sh"
# macOS
"<游戏目录>/Rhythm Doctor.app/Contents/MacOS/run_bepinex.sh"
```

Steam 里可以把启动选项设成 `"<上面那个脚本>" %command%`，这样点「开始游戏」也会带 mod。

### 卸载

```powershell
# Windows
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```
```sh
# macOS / Linux
sh uninstall.sh --game-dir "/path/to/Rhythm Doctor"
```

游戏本体文件（`Rhythm Doctor_Data`）不会被改写，卸载后不需要 Steam 校验修复。

---

## 平台与面板

| 平台 | 加载器 | 面板 | 说明 |
|---|---|---|---|
| Windows x64 | BepInEx 5.4.23.6（Doorstop `winhttp.dll`） | `panel-native`（GraalVM native image，254 MB，无 JRE） | 默认；也可以用 `-Jvm` 换成 jpackage 面板 |
| Windows x64 | 同上 | `panel`（jpackage app image，111 MB，自带裁剪 JRE） | 启动稍慢，兼容性最好（含 Win7 + OpenGL 回退） |
| macOS | BepInEx 5.4.23.6（`libdoorstop.dylib`） | **`panel-jvm`（jar + 系统 Java）** | native image / jpackage 都是分平台产物，这里只发 jar |
| Linux x64 | BepInEx 5.4.23.6（`libdoorstop.so`） | **`panel-jvm`（jar + 系统 Java）** | 同上 |

`panel-jvm` 就是 `studio` 工程的全部 jar 加一个 `run.sh` / `run.cmd`。mod 启动面板时按这个顺序找：

```
Windows : DetRender\panel-native\RDDetRenderStudio.exe → DetRender\panel\RDDetRenderStudio.exe
macOS   : DetRender\panel\RDDetRenderStudio.app/Contents/MacOS/RDDetRenderStudio → DetRender\panel-jvm\run.sh
Linux   : DetRender\panel\bin\RDDetRenderStudio → DetRender\panel-jvm\run.sh
```

`DetRender` 在 Windows/Linux 上是游戏根目录下，在 macOS 上是 `Rhythm Doctor.app/Contents/MacOS` 下
（等于 `AppDomain.CurrentDomain.BaseDirectory`）。

---

## 使用

1. 启动游戏 → 关卡编辑器 → 打开一个关卡
2. 左上角菜单（三条横线）→ **Deterministic Render**
3. 面板里选帧率、渲染倍率、输出码率，点 **Start**
4. 产物：`文档\Rhythm Doctor\DetRender\<关卡名>_<时间戳>\out.mp4`

面板参数

| 项 | 说明 |
|---|---|
| 帧率 | 30 / 60 / 120 / 240，越高越平滑，体积线性增长 |
| 渲染倍率 | 画面分辨率倍率（1x = 游戏窗口分辨率） |
| 输出码率 | 0 = 自动（CRF 17）；其他值走 ABR。4K120 建议 25–40 Mbps |

日志：`<游戏目录>\DetRender\log.txt`（每次渲染重置）。里面能确认三件事：`hook: ... ok`（补丁装上了）、
`N cue(s)`（音效抓到了多少）、`last sample ends at X.XXs`（音轨实际长度）。

---

## 从源码构建

需要 Windows + PowerShell 5.1 + .NET Framework 4.8（编译 C# 与打包）；面板构建需要 JDK；
GraalVM native 面板还需要 MSVC 与 Liberica NIK（可选）。

```powershell
# 1. C# 侧：渲染器 + 补丁器
powershell -ExecutionPolicy Bypass -File .\build\build-mod.ps1 -CompileOnly

# 2. 装进游戏（BepInEx 形式，内存补丁；需要游戏已关闭）
powershell -ExecutionPolicy Bypass -File .\build\build-bepinex.ps1

# 3. 面板
powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1              # jpackage（Windows）
powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1 -JarOnly     # panel-jvm（跨平台）
powershell -ExecutionPolicy Bypass -File .\build\build-panel-native.ps1           # native image（约 8 分钟）

# 4. 三个发布包
powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1
```

产物：

```
build\out\RDDetRender.dll                    渲染器（Managed 用）
build\out\RDDetRender.Patcher.exe            旧版磁盘补丁器（可选）
build\out\bepinex-patcher\                   内存 IL 补丁器
build\out\bepinex-plugin\RDDetRender.dll     BepInEx 插件形态（macOS/Linux 用）
panel\  panel-native\  panel-jvm\            三种面板
release\RDDetRender-1.2.0-*.zip              发布资产
```

把 `release\` 里的三个 zip 传到 GitHub Release（tag `v1.2.0`），安装脚本按文件名下载它们：

```
RDDetRender-1.2.0-win64-native.zip
RDDetRender-1.2.0-win64-jvm.zip
RDDetRender-1.2.0-jvm.zip
```

### 目录结构

```
src\                     C# 渲染器 / IL 补丁器（8 个文件）
  RDDetRender.cs         主逻辑：管理器、时钟、音效记录与混音、ffmpeg、HTTP 桥
  Patcher.cs             旧版磁盘补丁器（改写 Assembly-CSharp.dll）
  BepInExPatcher.cs      BepInEx preloader 补丁器（内存改写，等价功能）
  BepInExPlugin.cs       BepInEx 插件入口（macOS/Linux 用它加载渲染器）
  StudioGui.cs           游戏内 IMGUI 外壳（把面板画面贴进游戏帧）
  StudioLink.cs          127.0.0.1:51789 协议
  SfxBaker.cs            抓 AudioClip 的 PCM 并缓存成 wav
  FramePipeline.cs       Unity 读回 → ffmpeg stdin
studio\                  Compose Multiplatform 面板（Kotlin）
build\                   构建脚本
install\wire-managed.ps1 Windows 安装后置步骤（注册 Managed 程序集）
install.ps1 / install.sh 在线安装器
```

---

## 排错

**菜单里没有 Deterministic Render / 面板打不开**
看 `<游戏目录>\BepInEx\LogOutput.log` 有没有 `[RDDetRender] patched ... call site(s)`。没有就是
BepInEx 没注入：确认 `winhttp.dll`、`doorstop_config.ini`、`.doorstop_version` 三个文件还在
（Steam「校验文件完整性」会删掉它们，重新跑一次安装即可）。

**渲染出来没有声音 / 声音不全**
看日志里的 `sfx:` 行。`N cue(s) not found` 表示引用了游戏内置音效（不走文件），这些本来就不会混进去；
`N DROPPED` 说明 cue 超过上限（当前 200000，正常不会碰到）。

**视频比声音短**
日志里 `N cue(s) run past the picture` 是判据。`out.mp4` 会按 `max(画面, 最后一个样本 + 0.3s)` 出，
如果音轨被截断说明 ffmpeg 版本太老——换 5.x 以上的构建。

**画面里精灵图速度不对**
`TempoStudio.Core.dll` / `DOTween.dll` 也需要重定向时钟。`build-bepinex.ps1` 会一起编译；
`--scan <dll>` 可以列出任意程序集里所有 Unity 时钟调用点。

**macOS 上点渲染没反应**
确认 `DetRender/panel-jvm/run.sh` 可执行，且 `java -version` 是 21+。日志里 `studio launched:` 一行会
写明用了哪个面板。

---

## 许可

MIT，见 [LICENSE](LICENSE)。
