# RD DetRender

给 [Rhythm Doctor](https://rhythmdr.com/) 关卡编辑器加一个 **Deterministic Render** 菜单项：一键把整关
按固定步长逐帧渲染成 MP4，画面与音效严格按拍点对齐。用于关卡预览、宣传片、逐帧校对。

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

> 仓库 slug 目前是占位符 `OWNER/rd-detrender`。建好 GitHub 仓库后把 README 与两个安装脚本里的
> `OWNER` 全部换掉：
>
> ```sh
> grep -rl OWNER . | xargs sed -i 's/OWNER/你的账号/g'
> ```

### Windows（PowerShell）

标准安装，**不需要 BepInEx**：

```powershell
irm https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.ps1 | iex
```

指定游戏目录 / 换面板 / 兼容模式：

```powershell
# 指定游戏目录（默认自动找 Steam 库）
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.ps1))) -GameDir "D:\Steam\steamapps\common\Rhythm Doctor"

# 用 jpackage 面板（111 MB，自带裁剪 JRE）而不是 native 面板（254 MB，启动更快）
... -Jvm

# BepInEx 兼容模式：给已经装了别的 BepInEx mod 的机器（内存补丁，不改写游戏文件）
... -BepInEx
```

### macOS / Linux（bash）

```sh
curl -fsSL https://raw.githubusercontent.com/OWNER/rd-detrender/main/install.sh | sh
```

```sh
sh install.sh --game-dir "/path/to/Rhythm Doctor"
sh install.sh --from-zip ./RDDetRender-1.2.0-jvm.zip     # 离线
```

这两个平台走 **BepInEx + JVM 面板**：`RDDetRender.Patcher.exe` 是 .NET Framework 程序（要 mono），
而 native image / jpackage 面板都是分平台产物。前提：

```sh
# macOS
brew install openjdk@21 ffmpeg
# Debian / Ubuntu
sudo apt install openjdk-21-jdk ffmpeg
# Fedora
sudo dnf install java-21-openjdk ffmpeg
```

启动方式（BepInEx 在 Linux/macOS 上靠启动脚本注入）：

```sh
# Linux
"<游戏目录>/run_bepinex.sh"
# macOS
"<游戏目录>/Rhythm Doctor.app/Contents/MacOS/run_bepinex.sh"
```

Steam 里把启动选项设成 `"<上面那个脚本>" %command%`，点「开始游戏」也会带上 mod。

### 卸载

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1            # Windows
```
```sh
sh uninstall.sh --game-dir "/path/to/Rhythm Doctor"                 # macOS / Linux
```

标准安装会从 `*.detrender_orig` 还原 `Assembly-CSharp` / `TempoStudio.Core` / `DOTween` /
`Assembly-CSharp-firstpass`，并删掉两个 Unity JSON 里的条目。

---

## 两种安装模式

| | 标准（默认） | BepInEx 兼容模式 |
|---|---|---|
| 原理 | `RDDetRender.Patcher.exe` 直接改写 `Managed\*.dll`，入口写进两个 Unity JSON | preloader 在**内存**里改写 IL，插件调用 `Bootstrap.Init()` |
| 需要 BepInEx | 不需要 | 需要（包里已带 5.4.23.6） |
| 和别的 mod 共存 | 会和同样改写程序集的 mod 冲突 | 天然共存 |
| Steam「校验文件完整性」 | 会还原，重跑安装即可 | 不受影响 |
| 支持平台 | Windows | Windows / macOS / Linux |

BepInEx 模式的构建脚本在 [`optional/bepinex/`](optional/bepinex/)，产物是
`RDDetRender-<ver>-win64-bepinex.zip` 与 `RDDetRender-<ver>-jvm.zip`。

### 面板

| 面板 | 体积 | 平台 | 说明 |
|---|---|---|---|
| `panel-native` | 254 MB | Windows x64 | GraalVM native image，无 JRE，启动最快 |
| `panel` | 111 MB | Windows x64 | jpackage app image，带裁剪 JRE，兼容性最好（Win7 + OpenGL 回退） |
| `panel-jvm` | 34 MB | 全平台 | jar 集合 + `run.sh` / `run.cmd`，用系统 Java 21+ |

mod 启动面板时按这个顺序找：

```
Windows : DetRender\panel-native\RDDetRenderStudio.exe → DetRender\panel\RDDetRenderStudio.exe
macOS   : DetRender\panel\RDDetRenderStudio.app/Contents/MacOS/RDDetRenderStudio → DetRender\panel-jvm\run.sh
Linux   : DetRender\panel\bin\RDDetRenderStudio → DetRender\panel-jvm\run.sh
```

`DetRender` 在 Windows/Linux 上是游戏根目录下，在 macOS 上是 `Rhythm Doctor.app/Contents/MacOS`
（等于 `AppDomain.CurrentDomain.BaseDirectory`）。

---

## 使用

1. 启动游戏 → 关卡编辑器 → 打开一个关卡
2. 左上角菜单（三条横线）→ **Deterministic Render**
3. 面板里选帧率、渲染倍率、输出码率，点 **Start**
4. 产物：`文档\Rhythm Doctor\DetRender\<关卡名>_<时间戳>\out.mp4`

| 参数 | 说明 |
|---|---|
| 帧率 | 30 / 60 / 120 / 240，越高越平滑，体积线性增长 |
| 渲染倍率 | 画面分辨率倍率（1x = 游戏窗口分辨率） |
| 输出码率 | 0 = 自动（CRF 17）；其他值走 ABR。4K120 建议 25–40 Mbps |

日志：`<游戏目录>\DetRender\log.txt`（每次渲染重置）。里面能确认三件事：`hook: ...`（补丁装上了）、
`N cue(s)`（音效抓到多少）、`last sample ends at X.XXs`（音轨实际长度）。

---

## 从源码构建

需要 Windows + PowerShell 5.1 + .NET Framework 4.8（编译 C# 与打包）；面板需要 JDK 21+；
native 面板另外需要 MSVC（VS 2022 的「使用 C++ 的桌面开发」）和一个 GraalVM 25。
面板的 native-image 走 [Nucleus](https://nucleusframework.dev) 的 `packageGraalvmNative`：
reflection / resource / JNI 元数据（含 AWT、Java2D、Skiko、jawt.dll、skiko.dll）由插件自动生成，
仓库里没有手写的 JSON，也不再需要 native-image-agent 跑一遍。Nucleus 默认会自己下载 GraalVM CE；
下载不畅时把 `GRAALVM_HOME` 指向本机 GraalVM（Liberica NIK 的 full 包也可以，脚本也会自动扫描
`tools\graalvm` 与 `tools\nik`）。

```powershell
# 1. C# 侧：渲染器 + 磁盘补丁器（输出到 build\out）
powershell -ExecutionPolicy Bypass -File .\build\build-mod.ps1 -CompileOnly

# 2. 装进游戏（标准模式）
powershell -ExecutionPolicy Bypass -File .\build\build-mod.ps1

# 3. 面板
powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1              # jpackage（Windows）
powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1 -JarOnly     # panel-jvm（跨平台）
powershell -ExecutionPolicy Bypass -File .\build\build-panel-native.ps1           # native image（约 8 分钟）

# 4. 发布包（四个资产）
powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1 -WithBepInEx
```

BepInEx 模式单独构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\optional\bepinex\build.ps1
```

产物：

```
build\out\RDDetRender.dll                    渲染器（Managed 用）
build\out\RDDetRender.Patcher.exe            磁盘补丁器（标准安装）
build\out\bepinex-patcher\                   内存 IL 补丁器（BepInEx 模式）
build\out\bepinex-plugin\RDDetRender.dll     插件入口（macOS / Linux）
panel\  panel-native\  panel-jvm\            三种面板
release\RDDetRender-1.2.0-*.zip              发布资产
```

把 `release\` 里的 zip 传到 GitHub Release（tag `v1.2.0`），安装脚本按文件名下载：

```
RDDetRender-1.2.0-win64-native.zip
RDDetRender-1.2.0-win64-jvm.zip
RDDetRender-1.2.0-win64-bepinex.zip
RDDetRender-1.2.0-jvm.zip
```

### 目录结构

```
src\                     C# 渲染器 / 磁盘补丁器
  RDDetRender.cs         主逻辑：管理器、时钟、音效记录与混音、ffmpeg、HTTP 桥
  Patcher.cs             磁盘补丁器（改写 Managed\*.dll，标准安装）
  StudioGui.cs           游戏内 IMGUI 外壳（把面板画面贴进游戏帧）
  StudioLink.cs          127.0.0.1:51789 协议
  SfxBaker.cs            抓 AudioClip 的 PCM 并缓存成 wav
  FramePipeline.cs       Unity 读回 → ffmpeg stdin
optional\bepinex\        BepInEx 兼容模式（可选构建）
  BepInExPatcher.cs      内存 IL 补丁器
  BepInExPlugin.cs       插件入口
  build.ps1              只编译这两个产物
studio\                  Compose Multiplatform 面板（Kotlin）
build\                   构建与打包脚本
install\wire-managed.ps1 BepInEx 模式的后置步骤（注册 Managed 程序集）
install.ps1 / install.sh 在线安装器
```

---

## 排错

**菜单里没有 Deterministic Render**
标准安装看 `DetRender\log.txt` 有没有 `bootstrap ok`；BepInEx 模式看
`BepInEx\LogOutput.log` 有没有 `[RDDetRender] patched ... call site(s)`。后者没有输出通常是
`winhttp.dll` / `doorstop_config.ini` / `.doorstop_version` 被 Steam 校验删掉了，重跑安装即可。

**Steam 校验之后就不生效了**
这是标准模式的正常代价（程序集被还原成原版）。重跑 `install.ps1`，或改用 `-BepInEx`。

**渲染出来没有声音 / 声音不全**
看日志里的 `sfx:` 行。`N cue(s) not found` 表示引用了游戏内置音效（不走文件），这些本来就不会混进去；
`N DROPPED` 说明 cue 超过上限（当前 200000，正常不会碰到）。

**视频比声音短**
日志里 `N cue(s) run past the picture` 是判据。`out.mp4` 按 `max(画面, 最后一个样本 + 0.3s)` 出，
音轨被截断通常说明 ffmpeg 太老，换 5.x 以上的构建。

**画面里精灵图速度不对**
说明 `TempoStudio.Core.dll` / `DOTween.dll` 的时钟没重定向。标准模式重跑补丁器（它会打印每个
dll 的调用点数）；`RDDetRender.Patcher.exe --scan <dll>` 可以列出任意程序集里的 Unity 时钟调用点。

**macOS 上点渲染没反应**
确认 `DetRender/panel-jvm/run.sh` 存在、`java -version` 是 21+。日志里 `studio launched:` 会写明
用了哪个面板。

---

## 许可

MIT，见 [LICENSE](LICENSE)。
