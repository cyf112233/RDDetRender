// RDDetRender installer / uninstaller.
//   RDDetRender.Patcher.exe            -> install (backup + patch + json + dll copy)
//   RDDetRender.Patcher.exe --uninstall-> restore everything from the .detrender_orig backups
//
// What it changes in the game folder:
//   Rhythm Doctor_Data/Managed/Assembly-CSharp.dll          every AudioSettings.dspTime call -> RDDetRender.RenderClock.DspTime()
//   Rhythm Doctor_Data/Managed/RDDetRender.dll              the mod itself
//   Rhythm Doctor_Data/ScriptingAssemblies.json             preload the mod assembly
//   Rhythm Doctor_Data/RuntimeInitializeOnLoads.json        call RDDetRender.Bootstrap.Init() at startup
//
// Every file it touches is backed up next to the original with the suffix ".detrender_orig".

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RDDetRender.Patcher
{
    internal static class Program
    {
        private const string BackupSuffix = ".detrender_orig";
        private const string ModAssembly = "RDDetRender";
        private const string ModDllName = "RDDetRender.dll";
        private const string ClockType = "RDDetRender.RenderClock";
        private const string ClockMethod = "DspTime";
        private const string RealtimeMethod = "Realtime";
        private const string RealtimeFloatMethod = "RealtimeF";

        /// <summary>
        /// Secondary assemblies that read a clock of their own. captureFramerate slows Time.deltaTime
        /// but not dspTime and not realtimeSinceStartup, so each of these had a way to keep running
        /// at real speed while the picture advanced 1/fps at a time.
        /// </summary>
        private static readonly string[] ClockAssemblies =
        {
            "TempoStudio.Core.dll",          // BPM clock: every beat-synced sprite
            "DOTween.dll",                   // unscaled tweens: DOTweenComponent derives them from realtimeSinceStartup
            "Assembly-CSharp-firstpass.dll", // tk2d UI clocks
        };
        private const string FinishHookType = "RDDetRender.EndCounter";
        private const string FinishHookMethod = "OnFinishLevel";
        private const string FinishHookTarget = "Run";
        private const string SoundHookType = "RDDetRender.SoundLog";
        private const string SoundHookMethod = "OnPlaySound";
        private const string SoundEventType = "RDLevelEditor.LevelEvent_PlaySound";

        private static string s_gameDir;
        private static string s_dataDir;
        private static string s_managedDir;

        private static int Main(string[] args)
        {
            bool uninstall = false;
            bool check = false;
            string il = null;
            string ilDll = null;
            string callers = null;
            string scan = null;
            bool scanAll = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--uninstall" || args[i] == "-u") uninstall = true;
                else if (args[i] == "--check") check = true;
                else if (args[i] == "--scanall") scanAll = true;
                else if (args[i] == "--il" && i + 1 < args.Length) il = args[++i];
                else if (args[i] == "--il-dll" && i + 1 < args.Length) ilDll = args[++i];
                else if (args[i] == "--callers" && i + 1 < args.Length) callers = args[++i];
                else if (args[i] == "--scan" && i + 1 < args.Length) scan = args[++i];
                else if (args[i] == "--game" && i + 1 < args.Length) { s_gameDir = args[++i]; }
            }

            try
            {
                if (s_gameDir == null) s_gameDir = FindGameDir();
                if (s_gameDir == null)
                {
                    Console.Error.WriteLine("ERROR: could not locate the Rhythm Doctor folder. Pass --game \"<path>\".");
                    return 2;
                }
                s_dataDir = Path.Combine(s_gameDir, "Rhythm Doctor_Data");
                s_managedDir = Path.Combine(s_dataDir, "Managed");
                Console.WriteLine("game   : " + s_gameDir);

                if (uninstall) return Uninstall();
                if (check) return Check();
                if (il != null) return DumpIl(il, ilDll ?? "Assembly-CSharp.dll");
                if (scan != null) return ScanClocks(scan);
                if (callers != null) return FindCallers(callers);
                if (scanAll) return ScanAllClocks();
                return Install();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("ERROR: " + e);
                return 1;
            }
        }

        private static string FindGameDir()
        {
            // The patcher lives in <game>/DetRender, so walk upwards looking for the data folder.
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6 && dir != null; i++)
            {
                if (Directory.Exists(Path.Combine(dir, "Rhythm Doctor_Data")) && File.Exists(Path.Combine(dir, "Rhythm Doctor.exe")))
                    return dir.TrimEnd('\\');
                dir = Path.GetDirectoryName(dir.TrimEnd('\\'));
            }
            return null;
        }

        private static int Install()
        {
            string modSource = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ModDllName);
            if (!File.Exists(modSource)) modSource = Path.Combine(s_managedDir, ModDllName);
            if (!File.Exists(modSource))
            {
                Console.Error.WriteLine("ERROR: " + ModDllName + " not found - build it first (build.ps1 does both steps).");
                return 3;
            }

            string asmPath = Path.Combine(s_managedDir, "Assembly-CSharp.dll");
            if (!File.Exists(asmPath))
            {
                Console.Error.WriteLine("ERROR: " + asmPath + " not found.");
                return 3;
            }

            // 1. the mod dll
            string modTarget = Path.Combine(s_managedDir, ModDllName);
            if (!string.Equals(Path.GetFullPath(modSource), Path.GetFullPath(modTarget), StringComparison.OrdinalIgnoreCase))
                File.Copy(modSource, modTarget, true);
            Console.WriteLine("mod    : " + modTarget);

            // 2. the other assemblies that own a clock. dspTime and realtimeSinceStartup are the two
            // Unity time sources captureFramerate does not slow down, and each of these files reads
            // one of them: TempoStudio (BPM sprites), DOTween (unscaled tweens), tk2d (UI).
            //
            // These run BEFORE Assembly-CSharp on purpose. Cecil's assembly resolver keeps a
            // reference to every assembly it has to load, and the Assembly-CSharp patch makes it
            // load DOTween (the IL it rewrites mentions DOTween methods). A resolved module holds
            // its file open for the rest of the process, so patching DOTween afterwards always
            // failed with "file is in use" even with the game closed.
            foreach (string name in ClockAssemblies)
            {
                string path = Path.Combine(s_managedDir, name);
                if (!File.Exists(path)) { Console.WriteLine("skip    : " + name + " not found"); continue; }
                string otherBackup = path + BackupSuffix;
                if (!IsPatched(path)) File.Copy(path, otherBackup, true);
                if (!File.Exists(otherBackup)) { Console.WriteLine("WARN   : " + name + " already patched, no clean backup"); continue; }
                int n = PatchClockOnly(otherBackup, path);
                if (n < 0) { Console.WriteLine("skip    : " + name + " could not be written (see above)"); continue; }
                Console.WriteLine("patch  : " + n + " clock call site(s) in " + name + " redirected");
            }

            // 3. Assembly-CSharp.dll
            // Always patch from the clean backup: the hook set grows between versions, and a mod
            // update must not leave an older assembly (with only the dspTime rewrite) in place.
            string backup = asmPath + BackupSuffix;
            bool currentPatched = IsPatched(asmPath);
            if (!currentPatched)
            {
                File.Copy(asmPath, backup, true);
                Console.WriteLine("backup : " + Path.GetFileName(backup));
            }
            if (!File.Exists(backup))
            {
                Console.WriteLine("WARN   : Assembly-CSharp.dll is already patched and no clean backup exists - leaving it as is.");
            }
            else
            {
                int replaced = PatchAssembly(backup, asmPath);
                Console.WriteLine("patch  : " + replaced + " clock call site(s) redirected (dspTime + realtimeSinceStartup)");
                if (replaced <= 0)
                {
                    Console.Error.WriteLine("ERROR: no dspTime call sites found - the game build is not supported.");
                    File.Copy(backup, asmPath, true);
                    return 4;
                }
            }

            // 3. json wiring
            EditScriptingAssemblies();
            EditRuntimeInitializeOnLoads();

            Console.WriteLine();
            Console.WriteLine("DONE. Start the game, open the level editor, click the menu button -");
            Console.WriteLine("      there is now a \"Deterministic Render\" entry.");
            Console.WriteLine("      Undo at any time with:  RDDetRender.Patcher.exe --uninstall");
            return 0;
        }

        /// <summary>
        /// Read-only inspection: which hooks the current Assembly-CSharp.dll carries, and what the
        /// PlaySound event type looks like. Handy while the game is running (no file is written).
        /// </summary>
        private static int Check()
        {
            string asmPath = Path.Combine(s_managedDir, "Assembly-CSharp.dll");
            using (ModuleDefinition module = ModuleDefinition.ReadModule(asmPath, NewReaderParameters(asmPath)))
            {
                Console.WriteLine("dspTime -> RenderClock : " + CountClockCalls(module, false) + " call site(s)");

                // audio hooks: one line per hooked AudioManager entry point
                foreach (TypeDefinition type in module.GetTypes())
                {
                    if (type.FullName != "AudioManager") continue;
                    foreach (MethodDefinition m in type.Methods)
                    {
                        if (m.Name != "_Play" && m.Name != "_PlayImmediately" && m.Name != "_PlayFromExternalClip") continue;
                        bool hooked = m.HasBody && (HasHookCall(m, "OnPlay", SoundHookType) ||
                                                    HasHookCall(m, "OnPlayNow", SoundHookType) ||
                                                    HasHookCall(m, "OnPlayClip", SoundHookType));
                        Console.WriteLine("audio hook : AudioManager." + m.Name + (hooked ? "  [hooked]" : "  -"));
                    }
                }

                Console.WriteLine();
                Console.WriteLine("-- sound-related types (Play* methods) --");
                foreach (TypeDefinition type in module.GetTypes())
                {
                    if (type.Name.IndexOf("Sound", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    StringBuilder plays = new StringBuilder();
                    foreach (MethodDefinition m in type.Methods)
                    {
                        if (m.Name.StartsWith("Play", StringComparison.Ordinal) ||
                            m.Name.StartsWith("play", StringComparison.Ordinal))
                            plays.Append(m.Name).Append('(').Append(m.Parameters.Count).Append(") ");
                    }
                    if (plays.Length > 0) Console.WriteLine(type.FullName + " : " + plays);
                }

                // ---- who triggers hitsounds / beat sounds / counting sounds ----
                TypeDefinition soundData = null;
                foreach (TypeDefinition t in module.GetTypes())
                    if (t.FullName == "RDLevelEditor.SoundData") { soundData = t; break; }

                if (soundData != null)
                {
                    Console.WriteLine();
                    Console.WriteLine("-- RDLevelEditor.SoundData members --");
                    foreach (FieldDefinition f in soundData.Fields)
                        Console.WriteLine("  field " + f.FieldType.Name + " " + f.Name);
                    foreach (PropertyDefinition p in soundData.Properties)
                        Console.WriteLine("  prop  " + p.PropertyType.Name + " " + p.Name);
                    foreach (MethodDefinition m in soundData.Methods)
                        Console.WriteLine("  " + m.Name + "(" + JoinParams(m) + ")");
                }

                Console.WriteLine();
                Console.WriteLine("-- callers of SoundData.Play* --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr == null || mr.DeclaringType == null) continue;
                            if (mr.DeclaringType.FullName != "RDLevelEditor.SoundData") continue;
                            if (!mr.Name.StartsWith("Play", StringComparison.Ordinal)) continue;
                            Console.WriteLine("  " + t.FullName + "::" + m.Name + " -> " + mr.Name + "(" + mr.Parameters.Count + ")");
                            break;
                        }
                    }
                }

                Console.WriteLine();
                Console.WriteLine("-- methods named Play* --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.Name.StartsWith("Play", StringComparison.Ordinal)) continue;
                        Console.WriteLine("  " + t.FullName + "::" + m.Name + "(" + JoinParams(m) + ")");
                    }
                }

                Console.WriteLine();
                Console.WriteLine("-- callers of AudioSource.PlayOneShot / Play / PlayClipAtPoint --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr == null || mr.DeclaringType == null) continue;
                            if (mr.DeclaringType.FullName != "UnityEngine.AudioSource") continue;
                            if (mr.Name != "PlayOneShot" && mr.Name != "Play" && mr.Name != "PlayClipAtPoint") continue;
                            Console.WriteLine("  " + t.FullName + "::" + m.Name + " -> AudioSource." + mr.Name + "(" + mr.Parameters.Count + ")");
                            break;
                        }
                    }
                }
                Console.WriteLine();
                Console.WriteLine("-- callers of AudioManager one-shot APIs --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr == null || mr.DeclaringType == null) continue;
                            if (mr.DeclaringType.FullName != "AudioManager") continue;
                            if (mr.Name != "Play" && mr.Name != "_Play" && mr.Name != "PlayImmediately" &&
                                mr.Name != "_PlayImmediately" && mr.Name != "PlayExternal" && mr.Name != "_PlayFromExternalClip") continue;
                            Console.WriteLine("  " + t.FullName + "::" + m.Name + " -> AudioManager." + mr.Name + "(" + mr.Parameters.Count + ")");
                            break;
                        }
                    }
                }

                Console.WriteLine();
                Console.WriteLine("-- every type with Sound in the name (members) --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    if (t.Name.IndexOf("Sound", StringComparison.OrdinalIgnoreCase) < 0 &&
                        t.Name.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (t.FullName == "RDLevelEditor.SoundData") continue;
                    Console.WriteLine("  " + t.FullName);
                    foreach (FieldDefinition f in t.Fields)
                        Console.WriteLine("      field " + f.FieldType.Name + " " + f.Name);
                    foreach (MethodDefinition m in t.Methods)
                        Console.WriteLine("      " + m.Name + "(" + JoinParams(m) + ")");
                }

                Console.WriteLine();
                Console.WriteLine("-- methods anywhere named *Sound* --");
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (m.Name.IndexOf("Sound", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        Console.WriteLine("  " + t.FullName + "::" + m.Name + "(" + JoinParams(m) + ")");
                    }
                }
            }
            return 0;
        }

        /// <summary>
        /// Lists every method in one managed assembly that reads a Unity clock. Anything reading
        /// AudioSettings.dspTime outside Assembly-CSharp.dll is a clock the renderer does not
        /// replace, and every animation driven by it runs at real time instead of the frame grid.
        /// </summary>
        private static int ScanClocks(string dll)
        {
            string asmPath = Path.Combine(s_managedDir, dll);
            if (!File.Exists(asmPath))
            {
                Console.Error.WriteLine("ERROR: " + asmPath + " not found.");
                return 3;
            }
            string[] owners = { "UnityEngine.Time", "UnityEngine.AudioSettings", "UnityEngine.Animator" };
            using (ModuleDefinition module = ModuleDefinition.ReadModule(asmPath, NewReaderParameters(asmPath)))
            {
                foreach (TypeDefinition t in module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        List<string> hits = new List<string>();
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr == null) continue;
                            string owner = mr.DeclaringType.FullName;
                            bool match = false;
                            for (int k = 0; k < owners.Length; k++) if (owner == owners[k]) match = true;
                            if (match) hits.Add(mr.DeclaringType.Name + "." + mr.Name);
                        }
                        if (hits.Count == 0) continue;
                        Console.WriteLine(t.FullName + "::" + m.Name + "  ->  " + string.Join(", ", hits.ToArray()));
                    }
                }
            }
            return 0;
        }

        /// <summary>
        /// Counts every wall-clock / real-time read in every managed assembly so we can see which
        /// ones still advance at real speed while the renderer is stepping a fixed 1/fps clock.
        /// </summary>
        private static int ScanAllClocks()
        {
            // owner -> members that resolve to "real" time rather than the captured frame clock
            Dictionary<string, string[]> watch = new Dictionary<string, string[]>(StringComparer.Ordinal);
            watch["UnityEngine.Time"] = new[]
            {
                "get_time", "get_deltaTime", "get_unscaledTime", "get_unscaledDeltaTime",
                "get_smoothDeltaTime", "get_realtimeSinceStartup", "get_realtimeSinceStartupAsDouble",
                "get_timeSinceLevelLoad", "get_fixedTime", "get_fixedDeltaTime",
                "get_frameCount", "get_renderedFrameCount",
            };
            watch["UnityEngine.AudioSettings"] = new[] { "get_dspTime" };
            watch["UnityEngine.Animator"] = new[] { "Update", "SetUpdateMode" };
            watch["System.Diagnostics.Stopwatch"] = new[]
            {
                "GetTimestamp", "StartNew", "get_Elapsed", "get_ElapsedMilliseconds", "get_ElapsedTicks",
            };
            watch["System.DateTime"] = new[] { "get_Now", "get_UtcNow" };
            watch["System.Environment"] = new[] { "get_TickCount", "get_TickCount64" };

            Dictionary<string, int> hits = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, int> perDll = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (string file in Directory.GetFiles(s_managedDir, "*.dll"))
            {
                string dll = Path.GetFileName(file);
                if (dll == ModDllName) continue;
                ModuleDefinition module;
                try { module = ModuleDefinition.ReadModule(file, NewReaderParameters(file)); }
                catch { continue; }
                using (module)
                {
                    foreach (TypeDefinition type in module.GetTypes())
                    {
                        foreach (MethodDefinition method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            foreach (Instruction ins in method.Body.Instructions)
                            {
                                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                                MethodReference mr = ins.Operand as MethodReference;
                                if (mr == null || mr.DeclaringType == null) continue;
                                string[] members;
                                if (!watch.TryGetValue(mr.DeclaringType.FullName, out members)) continue;
                                bool match = false;
                                for (int i = 0; i < members.Length; i++) if (members[i] == mr.Name) match = true;
                                if (!match) continue;

                                string key = dll + "  " + mr.DeclaringType.Name + "." + mr.Name;
                                int c; hits.TryGetValue(key, out c); hits[key] = c + 1;
                                int p; perDll.TryGetValue(dll, out p); perDll[dll] = p + 1;
                            }
                        }
                    }
                }
            }

            List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(hits);
            list.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            {
                if (b.Value != a.Value) return b.Value.CompareTo(a.Value);
                return string.Compare(a.Key, b.Key, StringComparison.Ordinal);
            });
            Console.WriteLine("== real-time reads by call site ==");
            foreach (KeyValuePair<string, int> kv in list)
                Console.WriteLine(kv.Value.ToString().PadLeft(5) + "  " + kv.Key);

            List<KeyValuePair<string, int>> dlls = new List<KeyValuePair<string, int>>(perDll);
            dlls.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            { return b.Value.CompareTo(a.Value); });
            Console.WriteLine("== totals by assembly ==");
            foreach (KeyValuePair<string, int> kv in dlls)
                Console.WriteLine(kv.Value.ToString().PadLeft(5) + "  " + kv.Key);
            return 0;
        }

        /// <summary>Lists every call site of TypeFullName::member across the game assemblies.</summary>
        private static int FindCallers(string spec)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            string typeName = split > 0 ? spec.Substring(0, split) : null;
            string memberName = split > 0 ? spec.Substring(split + 2) : spec;
            int total = 0;

            foreach (string file in Directory.GetFiles(s_managedDir, "*.dll"))
            {
                string dll = Path.GetFileName(file);
                if (dll == ModDllName) continue;
                ModuleDefinition module;
                try { module = ModuleDefinition.ReadModule(file, NewReaderParameters(file)); }
                catch { continue; }
                using (module)
                {
                    foreach (TypeDefinition type in module.GetTypes())
                    {
                        foreach (MethodDefinition method in type.Methods)
                        {
                            if (!method.HasBody) continue;
                            foreach (Instruction ins in method.Body.Instructions)
                            {
                                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                                MethodReference mr = ins.Operand as MethodReference;
                                if (mr == null || mr.Name != memberName) continue;
                                if (typeName != null && (mr.DeclaringType == null || mr.DeclaringType.FullName != typeName)) continue;
                                Console.WriteLine(dll + "  " + type.FullName + "::" + method.Name);
                                total++;
                                break;   // one line per caller is enough
                            }
                        }
                    }
                }
            }
            Console.WriteLine("== " + total + " caller(s)");
            return 0;
        }

        private static int DumpIl(string spec, string dll)
        {
            string asmPath = Path.Combine(s_managedDir, dll);
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            string typeName = split > 0 ? spec.Substring(0, split) : spec;
            string methodName = split > 0 ? spec.Substring(split + 2) : null;

            using (ModuleDefinition module = ModuleDefinition.ReadModule(asmPath, NewReaderParameters(asmPath)))
            {
                foreach (TypeDefinition t in module.GetTypes())
                {
                    if (t.FullName != typeName) continue;
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (methodName != null && m.Name != methodName) continue;
                        Console.WriteLine("=== " + t.FullName + "::" + m.Name + "(" + JoinParams(m) + ")");
                        if (!m.HasBody) { Console.WriteLine("  <no body>"); continue; }
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            Console.WriteLine("  IL_" + ins.Offset.ToString("x4") + " " + ins.OpCode + " " + (ins.Operand ?? ""));
                        }
                        if (methodName != null) return 0;
                    }
                }
            }
            return 0;
        }

        private static string JoinParams(MethodDefinition m)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < m.Parameters.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(m.Parameters[i].ParameterType.Name).Append(' ').Append(m.Parameters[i].Name);
            }
            return sb.ToString();
        }

        private static int Uninstall()
        {
            RestoreOne("Assembly-CSharp.dll");
            foreach (string name in ClockAssemblies) RestoreOne(name);

            string mod = Path.Combine(s_managedDir, ModDllName);
            if (File.Exists(mod)) { File.Delete(mod); Console.WriteLine("removed : " + ModDllName); }

            RemoveJsonWiring();
            Console.WriteLine("DONE. Mod uninstalled.");
            return 0;
        }

        /// <summary>
        /// Replaces target with the freshly written tmp file. A running game keeps its assemblies
        /// mapped, so the swap can fail with a sharing violation - that is a "close the game", not a
        /// crash. Retries briefly because the loader sometimes releases the handle a moment late.
        /// </summary>
        private static bool SwapIn(string tmp, string target)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(tmp, target);
                    return true;
                }
                catch (IOException e) { Console.Error.WriteLine("swap   : " + e.GetType().Name + " " + e.Message); System.Threading.Thread.Sleep(200); }
                catch (UnauthorizedAccessException e) { Console.Error.WriteLine("swap   : " + e.GetType().Name + " " + e.Message); System.Threading.Thread.Sleep(200); }
            }
            // Delete + Move fails on Windows while the old file is still in the delete-pending
            // state (any open handle delays it by seconds). Overwriting in place works in that
            // window because it reuses the existing directory entry instead of removing it.
            try
            {
                File.Copy(tmp, target, true);
                File.Delete(tmp);
                return true;
            }
            catch (IOException e) { Console.Error.WriteLine("copy   : " + e.GetType().Name + " " + e.Message); }
            catch (UnauthorizedAccessException e) { Console.Error.WriteLine("copy   : " + e.GetType().Name + " " + e.Message); }
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }

        private static void RestoreOne(string dll)
        {
            string path = Path.Combine(s_managedDir, dll);
            string backup = path + BackupSuffix;
            if (File.Exists(backup))
            {
                File.Copy(backup, path, true);
                File.Delete(backup);
                Console.WriteLine("restored: " + dll);
            }
            else
            {
                Console.WriteLine("skip    : no backup for " + dll);
            }
        }

        // ------------------------------------------------------------------ IL patch
        // Cecil has to resolve the assemblies Assembly-CSharp references (DOTween etc.) while it
        // rewrites metadata, so the search path has to include the Managed folder.
        private static ReaderParameters NewReaderParameters(string assemblyPath)
        {
            DefaultAssemblyResolver resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(assemblyPath)));
            resolver.AddSearchDirectory(s_managedDir);
            return new ReaderParameters { ReadSymbols = false, AssemblyResolver = resolver };
        }

        private static bool IsPatched(string asmPath)
        {
            try
            {
                using (ModuleDefinition module = ModuleDefinition.ReadModule(asmPath, NewReaderParameters(asmPath)))
                {
                    return CountClockCalls(module, false) > 0;
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// Redirects AudioSettings.dspTime to the render clock in a secondary assembly, nothing else.
        ///
        /// TempoStudio.Core.dll owns TempoStudio.TSUnity, the clock every BPM-synced sprite in the
        /// level reads. It is a separate assembly from Assembly-CSharp.dll, so it kept reading the
        /// real dspTime during a render: the picture advances 1/fps per captured frame while that
        /// clock advanced by the real frame time (~80 ms at 12 captured fps), and every beat-driven
        /// sprite ended up playing roughly ten times too fast.
        /// </summary>
        private static int PatchClockOnly(string sourcePath, string targetPath)
        {
            using (ModuleDefinition module = ModuleDefinition.ReadModule(sourcePath, NewReaderParameters(sourcePath)))
            {
                ClockRefs refs = ClockRefs.Create(module);
                int replaced = 0;
                foreach (TypeDefinition type in module.Types)
                    replaced += PatchType(type, refs);

                if (replaced > 0)
                {
                    string tmp = targetPath + ".detrender_tmp";
                    try
                    {
                        module.Write(tmp);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine("WRITE  : " + Path.GetFileName(targetPath) + " - " +
                                                e.GetType().Name + ": " + e.Message);
                        return -1;
                    }
                    if (!File.Exists(tmp))
                    {
                        Console.Error.WriteLine("WRITE  : " + Path.GetFileName(targetPath) +
                                                " - Cecil produced no output file");
                        return -1;
                    }
                    if (!SwapIn(tmp, targetPath))
                    {
                        Console.Error.WriteLine("LOCKED : " + Path.GetFileName(targetPath) +
                                                " is in use - close the game and run this again.");
                        return -1;
                    }
                }
                return replaced;
            }
        }

        private static int PatchAssembly(string sourcePath, string targetPath)
        {
            using (ModuleDefinition module = ModuleDefinition.ReadModule(sourcePath, NewReaderParameters(sourcePath)))
            {
                ClockRefs refs = ClockRefs.Create(module);
                int replaced = 0;

                foreach (TypeDefinition type in module.Types)
                    replaced += PatchType(type, refs);

                int finishHooks = PatchFinishLevel(module, GetOrCreateFinishHookReference(module));
                Console.WriteLine("hook   : " + finishHooks + " finish-level event(s) reported to the renderer");

                int audioHooks = PatchAudioHooks(module);
                Console.WriteLine("hook   : " + audioHooks + " AudioManager one-shot hook(s) installed" +
                    (audioHooks == 0 ? " (AudioManager not found - no sound will be mixed in)" : ""));

                int heldHooks = PatchHeldClap(module);
                Console.WriteLine("hook   : " + heldHooks + " hold-clap length hook(s) installed");

                if (replaced > 0)
                {
                    // Write to a temp file first so a failure never leaves a half written assembly.
                    string tmp = targetPath + ".detrender_tmp";
                    module.Write(tmp);
                    if (!SwapIn(tmp, targetPath))
                    {
                        Console.Error.WriteLine("LOCKED : " + Path.GetFileName(targetPath) +
                                                " is in use - close the game and run this again.");
                        try { File.Copy(sourcePath, targetPath, true); } catch { }
                        return 5;
                    }
                }
                return replaced;
            }
        }

        /// <summary>The three synthetic-clock entry points a patched assembly can call.</summary>
        private sealed class ClockRefs
        {
            public MethodReference Dsp;
            public MethodReference RealtimeDouble;
            public MethodReference RealtimeFloat;
            public MethodReference LevelTime;
            public MethodReference UnscaledTime;
            public MethodReference FrameStep;
            public MethodReference UnscaledStep;

            public static ClockRefs Create(ModuleDefinition module)
            {
                ClockRefs refs = new ClockRefs();
                refs.Dsp = MakeClockRef(module, ClockMethod, module.TypeSystem.Double);
                refs.RealtimeDouble = MakeClockRef(module, RealtimeMethod, module.TypeSystem.Double);
                refs.RealtimeFloat = MakeClockRef(module, RealtimeFloatMethod, module.TypeSystem.Single);
                refs.LevelTime = MakeClockRef(module, "LevelTimeF", module.TypeSystem.Single);
                refs.UnscaledTime = MakeClockRef(module, "UnscaledTimeF", module.TypeSystem.Single);
                refs.FrameStep = MakeClockRef(module, "FrameStepF", module.TypeSystem.Single);
                refs.UnscaledStep = MakeClockRef(module, "UnscaledStepF", module.TypeSystem.Single);
                return refs;
            }
        }

        private static MethodReference MakeClockRef(ModuleDefinition module, string name, TypeReference returnType)
        {
            TypeReference typeRef = new TypeReference("RDDetRender", "RenderClock", module, GetOrAddModReference(module), false);
            MethodReference methodRef = new MethodReference(name, returnType, typeRef);
            methodRef.HasThis = false;
            return methodRef;
        }

        private static int PatchType(TypeDefinition type, ClockRefs refs)
        {
            int count = 0;
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction ins in method.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr == null || mr.DeclaringType == null) continue;
                    string owner = mr.DeclaringType.FullName;
                    MethodReference replacement = null;

                    if (owner == "UnityEngine.AudioSettings" && mr.Name == "get_dspTime")
                        replacement = refs.Dsp;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_realtimeSinceStartup")
                        replacement = refs.RealtimeFloat;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_realtimeSinceStartupAsDouble")
                        replacement = refs.RealtimeDouble;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_timeSinceLevelLoad")
                        replacement = refs.LevelTime;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_unscaledTime")
                        replacement = refs.UnscaledTime;
                    else if (owner == "UnityEngine.Time" &&
                             (mr.Name == "get_deltaTime" || mr.Name == "get_smoothDeltaTime"))
                        replacement = refs.FrameStep;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_unscaledDeltaTime")
                        replacement = refs.UnscaledStep;

                    if (replacement == null) continue;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = replacement;
                    count++;
                }
            }
            foreach (TypeDefinition nested in type.NestedTypes)
                count += PatchType(nested, refs);
            return count;
        }

        private static MethodReference GetOrCreateClockReference(ModuleDefinition module)
        {
            TypeReference typeRef = new TypeReference("RDDetRender", "RenderClock", module, GetOrAddModReference(module), false);
            MethodReference methodRef = new MethodReference(ClockMethod, module.TypeSystem.Double, typeRef);
            methodRef.HasThis = false;
            return methodRef;
        }

        private static MethodReference GetOrCreateFinishHookReference(ModuleDefinition module)
        {
            TypeReference typeRef = new TypeReference("RDDetRender", "EndCounter", module, GetOrAddModReference(module), false);
            MethodReference methodRef = new MethodReference(FinishHookMethod, module.TypeSystem.Void, typeRef);
            methodRef.HasThis = false;
            return methodRef;
        }

        /// <summary>
        /// Hooks the three AudioManager entry points every one-shot goes through:
        ///
        ///   _Play(name, time, volume, group, pitch, pan, startTruncation, ignore)  -> SoundLog.OnPlay
        ///   _PlayImmediately(name, volume, group, pitch, pan, ...)                 -> SoundLog.OnPlayNow
        ///   _PlayFromExternalClip(clip, time, volume, ignore, group, pitch, pan)   -> SoundLog.OnPlayClip
        ///
        /// scrConductor funnels beat sounds, counting sounds, hitsounds, clap/mistake sounds and the
        /// "Sounds" tab events into these, so one hook family covers the whole level soundtrack. The
        /// calls are prepended and their original arguments are left on the stack for the real body;
        /// nothing is skipped or reordered, so gameplay audio is untouched. Idempotent.
        /// </summary>
        private static int PatchAudioHooks(ModuleDefinition module)
        {
            TypeDefinition audio = null;
            foreach (TypeDefinition t in module.GetTypes())
                if (t.FullName == "AudioManager") { audio = t; break; }
            if (audio == null) return 0;

            int installed = 0;
            installed += HookAudioMethod(module, audio, "_Play", "OnPlay",
                new string[] { "snd", "time", "volume", "pitch", "pan", "startTruncation" });
            installed += HookAudioMethod(module, audio, "_PlayImmediately", "OnPlayNow",
                new string[] { "snd", "volume", "pitch", "pan" });
            installed += HookAudioMethod(module, audio, "_PlayFromExternalClip", "OnPlayClip",
                new string[] { "customClip", "time", "volume", "pitch", "pan" });
            return installed;
        }

        /// <summary>
        /// Beat.PlayHeldClapSound(float holdStart, float holdEnd) is the only place the game gives a
        /// looping hold sample an end time: it schedules the hold-start sound, then calls
        /// AudioSource.SetScheduledEndTime(holdEnd + conductor.startOfNextBar). The sound therefore
        /// lasts exactly holdEnd - holdStart seconds, so SoundLog brackets the call and labels the
        /// cues added inside it with that length instead of guessing from the file name.
        /// </summary>
        private static int PatchHeldClap(ModuleDefinition module)
        {
            TypeDefinition beat = null;
            foreach (TypeDefinition t in module.GetTypes())
                if (t.FullName == "Beat") { beat = t; break; }
            if (beat == null)
            {
                Console.WriteLine("WARN   : Beat not found, hold-clap hook skipped");
                return 0;
            }

            foreach (MethodDefinition method in beat.Methods)
            {
                if (method.Name != "PlayHeldClapSound") continue;
                if (!method.HasBody || method.Body.Instructions.Count == 0) continue;
                if (method.Parameters.Count != 2)
                {
                    Console.WriteLine("WARN   : Beat.PlayHeldClapSound has " + method.Parameters.Count +
                                      " parameter(s), expected 2 - hold-clap hook skipped");
                    return 0;
                }
                if (HasHookCall(method, "OnHeldClapBegin", SoundHookType)) return 1;   // already patched

                TypeReference hookRef = new TypeReference("RDDetRender", "SoundLog", module,
                                                          GetOrAddModReference(module), false);
                MethodReference begin = new MethodReference("OnHeldClapBegin", module.TypeSystem.Void, hookRef);
                begin.HasThis = false;
                begin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                begin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                MethodReference end = new MethodReference("OnHeldClapEnd", module.TypeSystem.Void, hookRef);
                end.HasThis = false;

                ILProcessor il = method.Body.GetILProcessor();
                Instruction first = method.Body.Instructions[0];
                // the original IL computes holdEnd - holdStart, so the order is (start, end)
                il.InsertBefore(first, LoadArgument(il, method.Parameters[0]));
                il.InsertBefore(first, LoadArgument(il, method.Parameters[1]));
                il.InsertBefore(first, il.Create(OpCodes.Call, begin));

                // every exit closes the window, otherwise a later cue would inherit the length
                Instruction[] all = new Instruction[method.Body.Instructions.Count];
                method.Body.Instructions.CopyTo(all, 0);
                int rets = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].OpCode != OpCodes.Ret) continue;
                    il.InsertBefore(all[i], il.Create(OpCodes.Call, end));
                    rets++;
                }
                Console.WriteLine("hook   : Beat.PlayHeldClapSound(" + method.Parameters[0].Name + ", " +
                                  method.Parameters[1].Name + ") -> SoundLog, " + rets + " exit(s)");
                return 1;
            }
            Console.WriteLine("WARN   : Beat.PlayHeldClapSound not found, hold-clap hook skipped");
            return 0;
        }

        private static int HookAudioMethod(ModuleDefinition module, TypeDefinition type, string methodName,
                                           string hookName, string[] argNames)
        {
            MethodDefinition method = null;
            foreach (MethodDefinition m in type.Methods)
                if (m.Name == methodName) { method = m; break; }

            if (method == null || !method.HasBody || method.Body.Instructions.Count == 0)
            {
                Console.WriteLine("WARN   : AudioManager." + methodName + " not found, sound hook skipped");
                return 0;
            }
            if (HasHookCall(method, hookName, SoundHookType))
            {
                return 1;   // already installed by an earlier build
            }

            // Resolve the parameter types from the method itself: this file has no reference to
            // UnityEngine, and the AudioClip type only exists there.
            ParameterDefinition[] args = new ParameterDefinition[argNames.Length];
            for (int i = 0; i < argNames.Length; i++)
            {
                args[i] = FindParameter(method, argNames[i]);
                if (args[i] == null)
                {
                    Console.WriteLine("WARN   : AudioManager." + methodName + " has no parameter '" + argNames[i] + "', hook skipped");
                    return 0;
                }
            }

            TypeReference hookRef = new TypeReference("RDDetRender", "SoundLog", module, GetOrAddModReference(module), false);
            MethodReference call = new MethodReference(hookName, module.TypeSystem.Void, hookRef);
            call.HasThis = false;
            for (int i = 0; i < args.Length; i++)
                call.Parameters.Add(new ParameterDefinition(module.ImportReference(args[i].ParameterType)));

            ILProcessor il = method.Body.GetILProcessor();
            Instruction first = method.Body.Instructions[0];
            for (int i = 0; i < args.Length; i++)
                il.InsertBefore(first, LoadArgument(il, args[i]));
            il.InsertBefore(first, il.Create(OpCodes.Call, call));
            return 1;
        }

        private static ParameterDefinition FindParameter(MethodDefinition method, string name)
        {
            foreach (ParameterDefinition p in method.Parameters)
                if (p.Name == name) return p;
            return null;
        }

        /// <summary>ldarg for a parameter, using the short forms where they exist.</summary>
        private static Instruction LoadArgument(ILProcessor il, ParameterDefinition p)        {
            int index = p.Index + 1;    // Parameters does not count 'this'
            if (index == 0) return il.Create(OpCodes.Ldarg_0);
            if (index == 1) return il.Create(OpCodes.Ldarg_1);
            if (index == 2) return il.Create(OpCodes.Ldarg_2);
            if (index == 3) return il.Create(OpCodes.Ldarg_3);
            return il.Create(OpCodes.Ldarg_S, p);
        }

        private static AssemblyNameReference GetOrAddModReference(ModuleDefinition module)
        {
            foreach (AssemblyNameReference r in module.AssemblyReferences)
            {
                if (r.Name == ModAssembly) return r;
            }
            AssemblyNameReference asmRef = new AssemblyNameReference(ModAssembly, new Version(1, 0, 0, 0));
            module.AssemblyReferences.Add(asmRef);
            return asmRef;
        }

        /// <summary>
        /// LevelEvent_FinishLevel.Run() is the only place the game itself announces "the level is over".
        /// The renderer wants to know how many of them actually executed, so a call to
        /// RDDetRender.EndCounter.OnFinishLevel() is prepended. Idempotent: re-running never doubles it.
        /// </summary>
        private static int PatchFinishLevel(ModuleDefinition module, MethodReference hook)
        {
            int patched = 0;
            foreach (TypeDefinition type in module.Types)
            {
                if (type.FullName != "RDLevelEditor.LevelEvent_FinishLevel") continue;
                foreach (MethodDefinition method in type.Methods)
                {
                    if (method.Name != FinishHookTarget || !method.HasBody) continue;
                    if (method.Body.Instructions.Count == 0) continue;
                    if (HasFinishHookCall(method)) continue;

                    ILProcessor il = method.Body.GetILProcessor();
                    il.InsertBefore(method.Body.Instructions[0], il.Create(OpCodes.Call, hook));
                    patched++;
                }
            }
            return patched;
        }

        private static bool HasFinishHookCall(MethodDefinition method)
        {
            return HasHookCall(method, FinishHookMethod, FinishHookType);
        }

        private static bool HasHookCall(MethodDefinition method, string name, string declaringType)
        {
            foreach (Instruction ins in method.Body.Instructions)
            {
                MethodReference mr = ins.Operand as MethodReference;
                if (mr == null) continue;
                if (mr.Name == name && mr.DeclaringType != null && mr.DeclaringType.FullName == declaringType) return true;
            }
            return false;
        }

        private static int CountClockCalls(ModuleDefinition module, bool verbose)
        {
            int count = 0;
            foreach (TypeDefinition type in module.Types)
                count += CountInType(type);
            return count;
        }

        private static int CountInType(TypeDefinition type)
        {
            int count = 0;
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction ins in method.Body.Instructions)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr == null) continue;
                    if (mr.DeclaringType == null || mr.DeclaringType.FullName != ClockType) continue;
                    if (mr.Name == ClockMethod || mr.Name == RealtimeMethod || mr.Name == RealtimeFloatMethod ||
                        mr.Name == "LevelTimeF" || mr.Name == "UnscaledTimeF" ||
                        mr.Name == "FrameStepF" || mr.Name == "UnscaledStepF") count++;
                }
            }
            foreach (TypeDefinition nested in type.NestedTypes) count += CountInType(nested);
            return count;
        }

        // ------------------------------------------------------------------ json wiring
        // The json files are patched in place (never restored from a copy) so that a game update
        // which rewrites them does not lose its own changes when this mod is reinstalled.
        private static void EditScriptingAssemblies()
        {
            string path = Path.Combine(s_dataDir, "ScriptingAssemblies.json");
            if (!File.Exists(path)) { Console.WriteLine("WARN   : ScriptingAssemblies.json missing"); return; }

            string json = File.ReadAllText(path);
            if (json.Contains("\"" + ModDllName + "\""))
            {
                Console.WriteLine("json   : already listed in ScriptingAssemblies.json");
                return;
            }

            int namesEnd = json.IndexOf(']');
            int typesStart = json.IndexOf("\"types\"");
            int typesEnd = json.LastIndexOf(']');
            if (namesEnd < 0 || typesStart < 0 || typesEnd < 0)
            {
                Console.WriteLine("WARN   : unexpected ScriptingAssemblies.json layout");
                return;
            }

            json = json.Insert(typesEnd, ",16");
            json = json.Insert(namesEnd, ",\"" + ModDllName + "\"");
            File.WriteAllText(path, json);
            Console.WriteLine("json   : ScriptingAssemblies.json += " + ModDllName);
        }

        private static void EditRuntimeInitializeOnLoads()
        {
            string path = Path.Combine(s_dataDir, "RuntimeInitializeOnLoads.json");
            if (!File.Exists(path)) { Console.WriteLine("WARN   : RuntimeInitializeOnLoads.json missing"); return; }

            string json = File.ReadAllText(path);
            if (json.Contains("\"" + ModAssembly + "\""))
            {
                Console.WriteLine("json   : already listed in RuntimeInitializeOnLoads.json");
                return;
            }

            int lastEnd = json.LastIndexOf(']');
            if (lastEnd < 0) { Console.WriteLine("WARN   : unexpected RuntimeInitializeOnLoads.json layout"); return; }

            string entry = EntryJson;
            string head = json.Substring(0, lastEnd).TrimEnd();
            if (!head.EndsWith("[")) entry = "," + entry;
            json = json.Substring(0, lastEnd) + entry + json.Substring(lastEnd);

            File.WriteAllText(path, json);
            Console.WriteLine("json   : RuntimeInitializeOnLoads.json += " + ModAssembly + ".Bootstrap.Init");
        }

        private static string EntryJson
        {
            get
            {
                return "{\"assemblyName\":\"" + ModAssembly + "\",\"nameSpace\":\"RDDetRender\",\"className\":\"Bootstrap\",\"methodName\":\"Init\",\"loadTypes\":1,\"isUnityClass\":false}";
            }
        }

        private static void RemoveJsonWiring()
        {
            string sa = Path.Combine(s_dataDir, "ScriptingAssemblies.json");
            if (File.Exists(sa))
            {
                string json = File.ReadAllText(sa);
                json = json.Replace(",\"" + ModDllName + "\"", string.Empty);
                int tail = json.LastIndexOf(",16]");
                if (tail >= 0) json = json.Remove(tail, 3);
                File.WriteAllText(sa, json);
                Console.WriteLine("json   : removed from ScriptingAssemblies.json");
            }

            string ri = Path.Combine(s_dataDir, "RuntimeInitializeOnLoads.json");
            if (File.Exists(ri))
            {
                string json = File.ReadAllText(ri);
                int at = json.IndexOf("\"assemblyName\":\"" + ModAssembly + "\"");
                if (at >= 0)
                {
                    int start = json.LastIndexOf('{', at);
                    int end = json.IndexOf('}', at);
                    if (start >= 0 && end > start)
                    {
                        int after = end + 1;
                        if (after < json.Length && json[after] == ',') after++;
                        else if (start > 0 && json[start - 1] == ',') start--;
                        json = json.Remove(start, after - start);
                        File.WriteAllText(ri, json);
                        Console.WriteLine("json   : removed from RuntimeInitializeOnLoads.json");
                    }
                }
            }
        }
    }
}
