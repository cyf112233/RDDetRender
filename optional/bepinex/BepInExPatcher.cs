// BepInEx 5 preloader patcher for RD DetRender.
//
// This is the standard-mod form of src/Patcher.cs: BepInEx hands us the raw
// Assembly-CSharp definition before the game loads it, and we rewrite it in memory. Nothing in
// Rhythm Doctor_Data is modified on disk, so Steam updates cannot break the installation.
//
// Contract: public static TargetDLLs + public static Patch(AssemblyDefinition).

using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RDDetRender.BepInExPatcher
{
    public static class Patcher
    {
        private const string ModAssembly = "RDDetRender";
        private const string ClockType = "RDDetRender.RenderClock";
        private const string FinishHookType = "RDDetRender.EndCounter";
        private const string FinishHookMethod = "OnFinishLevel";
        private const string SoundHookType = "RDDetRender.SoundLog";

        public static IEnumerable<string> TargetDLLs
        {
            get
            {
                yield return "Assembly-CSharp.dll";
                // DOTween owns the unscaled tweens: DOTweenComponent derives its delta from
                // Time.realtimeSinceStartupAsDouble, which captureFramerate does not slow down.
                // The on-disk installer could never write this file (it is mapped while the game
                // runs), so doing it here is the only way those tweens follow the render clock.
                yield return "DOTween.dll";
                // TempoStudio.TSUnity drives every BPM / sprite animation from dspTime. It lives in
                // its own assembly, so patching only Assembly-CSharp leaves those animations on the
                // wall clock: they finish in a fraction of the frames the render actually captures.
                yield return "TempoStudio.Core.dll";
                // CameraFilterPack image effects read Time.deltaTime in OnRenderImage. Levels that
                // use none of them never touch this assembly, but the on-disk installer patches it,
                // and the two modes should produce the same picture.
                yield return "Assembly-CSharp-firstpass.dll";
            }
        }

        public static void Initialize()
        {
            Console.WriteLine("[RDDetRender] preloader patcher initialised");
            Plog("preloader patcher initialised");
        }

        /// <summary>
        /// BepInEx's console output is not visible in Player.log and disk logging is off in this
        /// install, so the preloader keeps its own trace. That is the only place that shows whether
        /// a hook was actually installed into the assembly being loaded.
        ///
        /// The patcher DLL may be loaded from bytes, in which case Assembly.Location is empty, so
        /// the target folder is resolved from the game root instead of from the assembly.
        /// </summary>
        private static string s_logPath;

        private static void Plog(string message)
        {
            try
            {
                if (s_logPath == null)
                {
                    string root = null;
                    try
                    {
                        string dir = AppDomain.CurrentDomain.BaseDirectory;
                        for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
                        {
                            if (System.IO.Directory.Exists(System.IO.Path.Combine(dir, "BepInEx")))
                            { root = dir; break; }
                            dir = System.IO.Path.GetDirectoryName(dir.TrimEnd('\\'));
                        }
                    }
                    catch { }
                    s_logPath = root != null
                        ? System.IO.Path.Combine(root, "BepInEx", "patchers", "RDDetRender", "patcher.log")
                        : "patcher.log";
                }
                System.IO.File.AppendAllText(s_logPath,
                    DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        public static void Patch(AssemblyDefinition assembly)
        {
            if (assembly == null) return;
            string name = assembly.Name.Name;
            Plog("Patch(" + name + ") called");
            if (name != "Assembly-CSharp" && name != "DOTween" && name != "TempoStudio.Core" &&
                name != "Assembly-CSharp-firstpass") return;
            ModuleDefinition module = assembly.MainModule;

            // Cecil may need to resolve DOTween/Unity references while importing hook parameters.
            try
            {
                DefaultAssemblyResolver resolver = module.AssemblyResolver as DefaultAssemblyResolver;
                if (resolver != null && !string.IsNullOrEmpty(module.FileName))
                    resolver.AddSearchDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(module.FileName)));
            }
            catch { }

            ClockRefs clocks = ClockRefs.Create(module);
            // DOTween only needs the wall clock fixed. Its scaled tweens already run off
            // Time.deltaTime, which captureFramerate pins, so its delta calls are left alone -
            // rewriting a third-party tween engine's delta is riskier than it is useful.
            bool includeDelta = name != "DOTween";
            int replaced = 0;
            foreach (TypeDefinition type in module.Types)
                replaced += PatchClocks(type, clocks, includeDelta);

            if (name != "Assembly-CSharp")
            {
                Plog("  " + name + " clocks=" + replaced);
                Console.WriteLine("[RDDetRender] patched " + replaced + " clock call site(s) in " + name);
                return;
            }

            int finishHooks = PatchFinishLevel(module, GetOrCreateFinishHookReference(module));
            int audioHooks = PatchAudioHooks(module);
            int heldHooks = PatchHeldClap(module);

            Plog("  clocks=" + replaced + " finish=" + finishHooks + " audio=" + audioHooks +
                 " held=" + heldHooks);
            Console.WriteLine("[RDDetRender] patched " + replaced + " clock call site(s), " +
                              finishHooks + " finish hook(s), " + audioHooks + " audio hook(s), " +
                              heldHooks + " hold-clap hook(s)");
        }

        /// <summary>RenderClock entry points, one per Unity time source the game reads.</summary>
        private sealed class ClockRefs
        {
            public MethodReference Dsp;
            public MethodReference Realtime;
            public MethodReference RealtimeF;
            public MethodReference LevelTime;
            public MethodReference UnscaledTime;
            public MethodReference FrameStep;
            public MethodReference UnscaledStep;

            public static ClockRefs Create(ModuleDefinition module)
            {
                ClockRefs r = new ClockRefs();
                r.Dsp = Make(module, "DspTime", module.TypeSystem.Double);
                r.Realtime = Make(module, "Realtime", module.TypeSystem.Double);
                r.RealtimeF = Make(module, "RealtimeF", module.TypeSystem.Single);
                r.LevelTime = Make(module, "LevelTimeF", module.TypeSystem.Single);
                r.UnscaledTime = Make(module, "UnscaledTimeF", module.TypeSystem.Single);
                r.FrameStep = Make(module, "FrameStepF", module.TypeSystem.Single);
                r.UnscaledStep = Make(module, "UnscaledStepF", module.TypeSystem.Single);
                return r;
            }

            private static MethodReference Make(ModuleDefinition module, string name, TypeReference returnType)
            {
                TypeReference typeRef = new TypeReference("RDDetRender", "RenderClock", module,
                                                          GetOrAddModReference(module), false);
                MethodReference methodRef = new MethodReference(name, returnType, typeRef);
                methodRef.HasThis = false;
                return methodRef;
            }
        }

        private static int PatchClocks(TypeDefinition type, ClockRefs refs, bool includeDelta)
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
                        replacement = refs.RealtimeF;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_realtimeSinceStartupAsDouble")
                        replacement = refs.Realtime;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_timeSinceLevelLoad")
                        replacement = refs.LevelTime;
                    else if (owner == "UnityEngine.Time" && mr.Name == "get_unscaledTime")
                        replacement = refs.UnscaledTime;
                    else if (includeDelta && owner == "UnityEngine.Time" &&
                             (mr.Name == "get_deltaTime" || mr.Name == "get_smoothDeltaTime"))
                        replacement = refs.FrameStep;
                    else if (includeDelta && owner == "UnityEngine.Time" && mr.Name == "get_unscaledDeltaTime")
                        replacement = refs.UnscaledStep;

                    if (replacement == null) continue;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = replacement;
                    count++;
                }
            }
            foreach (TypeDefinition nested in type.NestedTypes)
                count += PatchClocks(nested, refs, includeDelta);
            return count;
        }

        private static MethodReference GetOrCreateFinishHookReference(ModuleDefinition module)
        {
            TypeReference typeRef = new TypeReference("RDDetRender", "EndCounter", module, GetOrAddModReference(module), false);
            MethodReference methodRef = new MethodReference(FinishHookMethod, module.TypeSystem.Void, typeRef);
            methodRef.HasThis = false;
            return methodRef;
        }

        private static AssemblyNameReference GetOrAddModReference(ModuleDefinition module)
        {
            foreach (AssemblyNameReference r in module.AssemblyReferences)
                if (r.Name == ModAssembly) return r;
            AssemblyNameReference reference = new AssemblyNameReference(ModAssembly, new Version(1, 0, 0, 0));
            module.AssemblyReferences.Add(reference);
            return reference;
        }

        private static int PatchFinishLevel(ModuleDefinition module, MethodReference hook)
        {
            int patched = 0;
            foreach (TypeDefinition type in module.Types)
            {
                if (type.FullName != "RDLevelEditor.LevelEvent_FinishLevel") continue;
                foreach (MethodDefinition method in type.Methods)
                {
                    if (method.Name != "Run" || !method.HasBody || method.Body.Instructions.Count == 0) continue;
                    if (HasHookCall(method, FinishHookMethod, FinishHookType)) continue;
                    ILProcessor il = method.Body.GetILProcessor();
                    il.InsertBefore(method.Body.Instructions[0], il.Create(OpCodes.Call, hook));
                    patched++;
                }
            }
            return patched;
        }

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

        private static int HookAudioMethod(ModuleDefinition module, TypeDefinition type, string methodName,
                                           string hookName, string[] argNames)
        {
            MethodDefinition method = null;
            foreach (MethodDefinition m in type.Methods)
                if (m.Name == methodName) { method = m; break; }
            if (method == null || !method.HasBody || method.Body.Instructions.Count == 0)
            {
                Console.WriteLine("[RDDetRender] AudioManager." + methodName + " not found, hook skipped");
                return 0;
            }
            if (HasHookCall(method, hookName, SoundHookType)) return 1;

            ParameterDefinition[] args = new ParameterDefinition[argNames.Length];
            for (int i = 0; i < argNames.Length; i++)
            {
                args[i] = FindParameter(method, argNames[i]);
                if (args[i] == null)
                {
                    Console.WriteLine("[RDDetRender] AudioManager." + methodName + " has no parameter '" + argNames[i] + "'");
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

        /// <summary>
        /// Beat.PlayHeldClapSound(float holdStart, float holdEnd) is the only place the game gives a
        /// looping hold sample an end time: it schedules the hold-start sound, then calls
        /// AudioSource.SetScheduledEndTime(holdEnd + conductor.startOfNextBar). The sound therefore
        /// lasts holdEnd - holdStart seconds. Bracket the call so SoundLog can label the cues added
        /// inside it with that exact length instead of guessing from the file name.
        /// </summary>
        private static int PatchHeldClap(ModuleDefinition module)
        {
            int found = 0;
            try
            {
                TypeDefinition beat = null;
                foreach (TypeDefinition t in module.GetTypes())
                    if (t.FullName == "Beat") { beat = t; break; }
                if (beat == null) { Plog("  hold: type Beat not found"); return 0; }
                foreach (MethodDefinition m in beat.Methods)
                    if (m.Name == "PlayHeldClapSound") found++;
                Plog("  hold: Beat has " + found + " PlayHeldClapSound overload(s)");
            }
            catch (Exception e) { Plog("  hold: scan failed " + e); return 0; }

            foreach (TypeDefinition type in module.GetTypes())
            {
                if (type.FullName != "Beat") continue;
                foreach (MethodDefinition method in type.Methods)
                {
                    if (method.Name != "PlayHeldClapSound") continue;
                    if (!method.HasBody || method.Body.Instructions.Count == 0) continue;
                    if (method.Parameters.Count != 2)
                    {
                        Plog("  hold: expected 2 parameters, got " + method.Parameters.Count);
                        Console.WriteLine("[RDDetRender] Beat.PlayHeldClapSound has " + method.Parameters.Count +
                                          " parameter(s), expected 2 - hold hook skipped");
                        return 0;
                    }
                    if (HasHookCall(method, "OnHeldClapBegin", SoundHookType))
                    {
                        Plog("  hold: already hooked");
                        return 1;
                    }

                    MethodReference begin = MakeHookReference(module, "OnHeldClapBegin",
                        new TypeReference[] { module.TypeSystem.Single, module.TypeSystem.Single });
                    MethodReference end = MakeHookReference(module, "OnHeldClapEnd", new TypeReference[0]);

                    ILProcessor il = method.Body.GetILProcessor();
                    Instruction first = method.Body.Instructions[0];
                    // argument order: (holdStart, holdEnd) - the IL subtracts arg2-arg1 for the length
                    il.InsertBefore(first, LoadArgument(il, method.Parameters[0]));
                    il.InsertBefore(first, LoadArgument(il, method.Parameters[1]));
                    il.InsertBefore(first, il.Create(OpCodes.Call, begin));

                    // every exit closes the window again, otherwise a later cue would inherit it
                    Instruction[] all = new Instruction[method.Body.Instructions.Count];
                    method.Body.Instructions.CopyTo(all, 0);
                    int rets = 0;
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i].OpCode != OpCodes.Ret) continue;
                        il.InsertBefore(all[i], il.Create(OpCodes.Call, end));
                        rets++;
                    }
                    Console.WriteLine("[RDDetRender] hold hook on Beat.PlayHeldClapSound (" +
                                      method.Parameters[0].Name + ", " + method.Parameters[1].Name + "), " +
                                      rets + " exit(s)");
                    Plog("  hold: hooked PlayHeldClapSound, " + rets + " exit(s)");
                    return 1;
                }
            }
            Plog("  hold: PlayHeldClapSound not found");
            Console.WriteLine("[RDDetRender] Beat.PlayHeldClapSound not found - hold hook skipped");
            return 0;
        }

        private static MethodReference MakeHookReference(ModuleDefinition module, string name, TypeReference[] parameters)
        {
            TypeReference hookRef = new TypeReference("RDDetRender", "SoundLog", module, GetOrAddModReference(module), false);
            MethodReference call = new MethodReference(name, module.TypeSystem.Void, hookRef);
            call.HasThis = false;
            for (int i = 0; i < parameters.Length; i++)
                call.Parameters.Add(new ParameterDefinition(parameters[i]));
            return call;
        }

        private static ParameterDefinition FindParameter(MethodDefinition method, string name)
        {
            foreach (ParameterDefinition p in method.Parameters)
                if (p.Name == name) return p;
            return null;
        }

        private static Instruction LoadArgument(ILProcessor il, ParameterDefinition p)
        {
            int index = p.Index + 1;
            if (index == 0) return il.Create(OpCodes.Ldarg_0);
            if (index == 1) return il.Create(OpCodes.Ldarg_1);
            if (index == 2) return il.Create(OpCodes.Ldarg_2);
            if (index == 3) return il.Create(OpCodes.Ldarg_3);
            return il.Create(OpCodes.Ldarg_S, p);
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
    }
}
