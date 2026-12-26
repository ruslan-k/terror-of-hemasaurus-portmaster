using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TohPatcher;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: TohPatcher <input.exe> <TohPortHelper.dll> <output.exe> [input_mg.dll output_mg.dll]");
            return 2;
        }

        string inputExe = Path.GetFullPath(args[0]);
        string helperDll = Path.GetFullPath(args[1]);
        string outputExe = Path.GetFullPath(args[2]);

        if (args.Length >= 5)
        {
            PatchMonoGameToGles3(Path.GetFullPath(args[3]), Path.GetFullPath(args[4]));
        }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(inputExe));
        resolver.AddSearchDirectory(Path.GetDirectoryName(helperDll));

        using var asm = AssemblyDefinition.ReadAssembly(inputExe, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
        using var helperAsm = AssemblyDefinition.ReadAssembly(helperDll, new ReaderParameters { AssemblyResolver = resolver });

        var mod = asm.MainModule;
        var helperMod = helperAsm.MainModule;

        MethodReference ImportHelper(string typeName, string methodName, int? paramCount = null)
        {
            var t = helperMod.GetType(typeName) ?? throw new Exception($"Helper type not found: {typeName}");
            var m = t.Methods.FirstOrDefault(x => x.Name == methodName && (!paramCount.HasValue || x.Parameters.Count == paramCount.Value))
                    ?? throw new Exception($"Helper method not found: {typeName}.{methodName}");
            return mod.ImportReference(m);
        }

        TypeDefinition GetType(string fullName) =>
            mod.GetType(fullName) ?? throw new Exception($"Target type not found: {fullName}");

        MethodDefinition GetMethod(TypeDefinition t, string name, int? paramCount = null) =>
            t.Methods.FirstOrDefault(m => m.Name == name && (!paramCount.HasValue || m.Parameters.Count == paramCount.Value))
            ?? throw new Exception($"Target method not found: {t.FullName}.{name}");

        // ------------------------------------------------------------
        // 1. Clean Steamworks bypass (prevents steam_api64.dll P/Invoke)
        // ------------------------------------------------------------
        var steamMgr = GetType("TerrorOfHemasaurus.SteamManager");
        ReplaceWithVoidRet(GetMethod(steamMgr, "Initialize"));
        ReplaceWithBoolRet(GetMethod(steamMgr, "IsSteamEnabled"), false);
        var game1 = GetType("TerrorOfHemasaurus.Game1");
        ReplaceWithVoidRet(GetMethod(game1, "HelloFacepunchSteamworks_Exiting"));
        Console.WriteLine("[Patch 1] SteamManager & SteamClient.Shutdown cleanly bypassed");

        // ------------------------------------------------------------
        // 2. Native handheld resolutions in ViewManager
        // ------------------------------------------------------------
        var viewMgr = GetType("TerrorOfHemasaurus.ViewManager");
        var regModesHelper = ImportHelper("TohPortHelper.PortPatches", "RegisterHandheldModes", 0);
        var ensureResHelper = ImportHelper("TohPortHelper.PortPatches", "EnsureHandheldResolutions", 1);

        // Register handheld modes before GetDefaultPCResolution & SetDefaults & populateResolutions
        foreach (string mName in new[] { "GetDefaultPCResolution", "SetDefaults", "populateResolutions" })
        {
            var m = GetMethod(viewMgr, mName);
            var il = m.Body.GetILProcessor();
            il.InsertBefore(m.Body.Instructions[0], Instruction.Create(OpCodes.Call, regModesHelper));
        }

        // Also ensure CurrentDisplayMode is always present at the end of populateResolutions()
        var popRes = GetMethod(viewMgr, "populateResolutions");
        var thisGameField = viewMgr.Fields.First(f => f.Name == "thisGame");
        var getGdMethod = mod.ImportReference(
            thisGameField.FieldType.Resolve().Properties.First(p => p.Name == "GraphicsDevice").GetMethod);
        InsertBeforeAllRetsSafe(popRes,
            Instruction.Create(OpCodes.Ldsfld, thisGameField),
            Instruction.Create(OpCodes.Callvirt, getGdMethod),
            Instruction.Create(OpCodes.Call, ensureResHelper));
        Console.WriteLine("[Patch 2] Handheld resolutions (640x480..1920x1080 + dynamic CurrentDisplayMode) added to ViewManager");

        // ------------------------------------------------------------
        // 3. BloomFilter mip-pyramid + half-res + zero-strength skip
        // ------------------------------------------------------------
        var bloomType = GetType("TerrorOfHemasaurus.BloomFilter");

        // 3a. UpdateResolution: call PortPatches.UpdateBloomTargets(this, width, height); if true -> ret;
        var updRes = GetMethod(bloomType, "UpdateResolution", 2);
        {
            var il = updRes.Body.GetILProcessor();
            var origFirst = updRes.Body.Instructions[0];
            var helper = ImportHelper("TohPortHelper.PortPatches", "UpdateBloomTargets", 3);
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_1));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_2));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
        }

        // 3b. BloomFilter.Draw(Texture2D inputTexture, int width, int height):
        //     var skipTex = PortPatches.TrySkipBloomDraw(this, ref width, ref height);
        //     if (skipTex != null) return skipTex;
        var bloomDraw = GetMethod(bloomType, "Draw", 3);
        {
            var il = bloomDraw.Body.GetILProcessor();
            var origFirst = bloomDraw.Body.Instructions[0];
            var helper = ImportHelper("TohPortHelper.PortPatches", "TrySkipBloomDraw", 3);
            var skipLocal = new VariableDefinition(bloomDraw.ReturnType);
            bloomDraw.Body.Variables.Add(skipLocal);
            bloomDraw.Body.InitLocals = true;

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarga, bloomDraw.Parameters[1]));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarga, bloomDraw.Parameters[2]));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Stloc, skipLocal));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldloc, skipLocal));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldloc, skipLocal));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
        }

        // 3c. Fix Story mode bloom draw in Game1.Draw so half-res bloom stretches to full screen
        //     Original in Story: spriteBatch.Draw(bloom, new Vector2(0f, 0f), Color.White)
        //     Replace with:      spriteBatch.Draw(bloom, new Rectangle(0, 0, graphics.PreferredBackBufferWidth, graphics.PreferredBackBufferHeight), Color.White)
        var game1Draw = GetMethod(game1, "Draw", 1);
        PatchStoryBloomDraw(mod, game1, game1Draw);
        Console.WriteLine("[Patch 3] BloomFilter mip pyramid + half-res + zero-strength skip + Story stretch fix applied");

        // ------------------------------------------------------------
        // 4. Defer 200.7 MiB BootUp logos + 436 MiB Music in AssetManager
        //    and unload BootUp textures on Menu entry
        // ------------------------------------------------------------
        var assetMgr = GetType("TerrorOfHemasaurus.AssetManager");
        var assetBase = assetMgr.NestedTypes.First(t => t.Name == "Asset");
        var assetLoad = GetMethod(assetBase, "Load", 1);
        var nameGetter = assetBase.Properties.First(p => p.Name == "name").GetMethod;
        var loadedSetter = assetBase.Properties.First(p => p.Name == "loaded").SetMethod;
        {
            var il = assetLoad.Body.GetILProcessor();
            var origFirst = assetLoad.Body.Instructions[0];
            var shouldSkip = ImportHelper("TohPortHelper.PortPatches", "ShouldSkipPreload", 1);
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, nameGetter));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, shouldSkip));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, loadedSetter));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
        }

        var bootUp = GetType("TerrorOfHemasaurus.BootUp");
        var bootLoad = GetMethod(bootUp, "LoadContent", 1);
        {
            var il = bootLoad.Body.GetILProcessor();
            var origFirst = bootLoad.Body.Instructions[0];
            var getBootCm = ImportHelper("TohPortHelper.PortPatches", "GetBootContentManager", 1);
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, getBootCm));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Starg, bootLoad.Parameters[0]));
        }

        var bootGotoMenu = GetMethod(bootUp, "GotoMenu", 0);
        {
            var unloadBoot = ImportHelper("TohPortHelper.PortPatches", "UnloadBootContent", 0);
            InsertBeforeAllRetsSafe(bootGotoMenu, Instruction.Create(OpCodes.Call, unloadBoot));
        }
        Console.WriteLine("[Patch 4] AssetManager defer + BootUp temporary ContentManager (frees 200.7 MiB on Menu entry) applied");

        // ------------------------------------------------------------
        // 5. Lazy on-demand MusicManager (saves ~405 MiB RAM!)
        // ------------------------------------------------------------
        var musicMgr = GetType("TerrorOfHemasaurus.MusicManager");
        HookBoolPrefix(GetMethod(musicMgr, "Initialize", 0), ImportHelper("TohPortHelper.LazyMusic", "Initialize", 0));
        HookBoolPrefix1Arg(GetMethod(musicMgr, "Update", 1), ImportHelper("TohPortHelper.LazyMusic", "Update", 1));
        HookBoolPrefix(GetMethod(musicMgr, "StopCurrentTrack", 0), ImportHelper("TohPortHelper.LazyMusic", "StopCurrentTrack", 0));
        HookBoolPrefix1Arg(GetMethod(musicMgr, "SwapTrack", 1), ImportHelper("TohPortHelper.LazyMusic", "SwapTrack", 1));
        HookBoolPrefix1Arg(GetMethod(musicMgr, "StartTrackFadeIn", 1), ImportHelper("TohPortHelper.LazyMusic", "StartTrackFadeIn", 1));
        HookBoolPrefix1Arg(GetMethod(musicMgr, "StartTrackNoFadeIn", 1), ImportHelper("TohPortHelper.LazyMusic", "StartTrackNoFadeIn", 1));

        var playNamed = ImportHelper("TohPortHelper.LazyMusic", "PlayNamed", 5);
        var stopNamed = ImportHelper("TohPortHelper.LazyMusic", "StopNamed", 1);

        // Hook Play*/Stop* convenience methods
        HookPlayNamed(GetMethod(musicMgr, "PlayTrack1", 0), playNamed, "track1", false, false, false, false);
        HookStopNamed(GetMethod(musicMgr, "StopTrack1", 0), stopNamed, "track1");
        HookPlayNamed(GetMethod(musicMgr, "PlayMenuTrack", 0), playNamed, "menuTrack", true, false, false, false);
        HookStopNamed(GetMethod(musicMgr, "StopMenuTrack", 0), stopNamed, "menuTrack");
        HookPlayNamed(GetMethod(musicMgr, "PlayBonusStageTrack", 0), playNamed, "bonusTrack", true, true, false, false);
        HookStopNamed(GetMethod(musicMgr, "StopBonusStageTrack", 0), stopNamed, "bonusTrack");
        HookPlayNamed(GetMethod(musicMgr, "PlayStageClearTrack", 0), playNamed, "stageclearTrack", false, false, true, false);
        HookPlayNamed(GetMethod(musicMgr, "PlayGameOverTrack", 0), playNamed, "gameOverTrack", false, false, true, true);
        HookPlayNamed(GetMethod(musicMgr, "PlayTrack2", 0), playNamed, "track2", true, true, false, false);
        HookPlayNamed(GetMethod(musicMgr, "PlayTrack3", 0), playNamed, "track3", true, true, false, false);
        HookPlayNamed(GetMethod(musicMgr, "PlayNewsTrack", 0), playNamed, "newsTrack", true, true, false, false);
        HookPlayNamed(GetMethod(musicMgr, "PlayBossTrack", 0), playNamed, "boss", true, true, false, false);
        HookPlayNamed(GetMethod(musicMgr, "PlayStoryTrack", 0), playNamed, "storyTrack", false, false, false, false);
        HookStopNamed(GetMethod(musicMgr, "StopStoryTrack", 0), stopNamed, "storyTrack");

        // Also redirect StageManager.LoadStage's direct `MusicManager.bonusTrack.Stop()` to `MusicManager.StopBonusStageTrack()`
        var stageMgr = GetType("TerrorOfHemasaurus.StageManager");
        var loadStage = GetMethod(stageMgr, "LoadStage", 1);
        {
            var bonusField = musicMgr.Fields.First(f => f.Name == "bonusTrack");
            var stopBonus = GetMethod(musicMgr, "StopBonusStageTrack", 0);
            var instrs = loadStage.Body.Instructions;
            for (int i = 0; i + 1 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldsfld && instrs[i].Operand is FieldReference fr && fr.Name == bonusField.Name &&
                    instrs[i + 1].OpCode == OpCodes.Callvirt && instrs[i + 1].Operand is MethodReference mr && mr.Name == "Stop")
                {
                    instrs[i].OpCode = OpCodes.Call;
                    instrs[i].Operand = stopBonus;
                    instrs[i + 1].OpCode = OpCodes.Nop;
                    instrs[i + 1].Operand = null;
                    break;
                }
            }
        }
        Console.WriteLine("[Patch 5] LazyMusic on-demand audio loader hooked cleanly");

        // ------------------------------------------------------------
        // 6. QA-only hooks (OFF by default unless TOH_QA_* env is set)
        // ------------------------------------------------------------
        var progData = GetType("TerrorOfHemasaurus.ProgressionData");
        var isUnlocked = GetMethod(progData, "IsStageUnlocked", 1);
        {
            var il = isUnlocked.Body.GetILProcessor();
            var origFirst = isUnlocked.Body.Instructions[0];
            var qaUnlock = ImportHelper("TohPortHelper.PortPatches", "ShouldQaUnlockAll", 0);
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, qaUnlock));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
        }

        var game1Update = GetMethod(game1, "Update", 1);
        {
            var qaUpdate = ImportHelper("TohPortHelper.QaHarness", "OnUpdate", 1);
            InsertBeforeAllRetsSafe(game1Update,
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Call, qaUpdate));
        }
        Console.WriteLine("[Patch 6] QA + runtime tuning hooks applied");

        // ------------------------------------------------------------
        // 7. Off-screen Building & Ambient Culling + Sleeping Block Fast-Skip
        //    + Zero-Alloc PeopleManager Y-Sort
        // ------------------------------------------------------------
        PatchWorldManagerBuildingCull(mod, ImportHelper("TohPortHelper.PortPatches", "IsBuildingOffscreen", 4));
        Console.WriteLine("[Patch 7] Off-screen building draw culling applied in WorldManager.Draw");

        PatchAmbientObjectCull(mod, ImportHelper("TohPortHelper.PortPatches", "IsPointOffscreenX", 3));
        Console.WriteLine("[Patch 8] Off-screen ambient object & light culling applied in AmbientObject.Draw/DrawLights");

        PatchSleepingBuildingBlockSkip(mod);
        Console.WriteLine("[Patch 9] Untouched sleeping BuildingBlock fast-skip applied in BuildingBlock.Update");

        PatchPeopleManagerZeroAllocSort(mod);
        Console.WriteLine("[Patch 10] Zero-allocation in-place Y-sort applied in PeopleManager.Update");

        var optDistField = mod.ImportReference(
            helperMod.GetType("TohPortHelper.PortConfig")!.Fields.First(f => f.Name == "OptDistortionSkip"));
        PatchGame1DistortionSkip(mod, optDistField);
        Console.WriteLine("[Patch 11] Idle distortionTarget + combinedTarget2 FBO pass skip applied in Game1.Draw");

        PatchAudioFloodThrottle(mod, ImportHelper("TohPortHelper.PortPatches", "CanPlaySfx", 2));
        Console.WriteLine("[Patch 12] Explosion & scream SFX flood throttle applied in AudioManager");

        PatchExtraCullingAndZeroAlloc(mod, ImportHelper("TohPortHelper.PortPatches", "IsPointOffscreenX", 3));
        Console.WriteLine("[Patch 13] Tile, People, Sleeping-Ambient culling + zero-alloc Monster sort applied");

        PatchDrawProfileHook(
            mod,
            ImportHelper("TohPortHelper.PortPatches", "BeginProfileSample", 0),
            ImportHelper("TohPortHelper.PortPatches", "EndDrawSample", 1));
        Console.WriteLine("[Patch 14] Lightweight Draw profiler hook applied (active only with TOH_PROFILE=1)");

        Directory.CreateDirectory(Path.GetDirectoryName(outputExe)!);
        asm.Write(outputExe);
        Console.WriteLine("Wrote patched assembly -> " + outputExe);
        return 0;
    }

    private static void PatchMonoGameToGles3(string inputDll, string outputDll)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(inputDll));

        using var asm = AssemblyDefinition.ReadAssembly(inputDll, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
        var mod = asm.MainModule;

        // 1. GraphicsDeviceManager.PlatformInitialize: request OpenGL ES 3.0 instead of Desktop GL 2.1
        var gdm = mod.GetType("Microsoft.Xna.Framework.GraphicsDeviceManager")
                  ?? throw new Exception("GraphicsDeviceManager not found");
        var platInit = gdm.Methods.First(m => m.Name == "PlatformInitialize");
        {
            var instrs = platInit.Body.Instructions;
            var il = platInit.Body.GetILProcessor();
            MethodReference setAttrRef = null;
            Instruction majorCall = null;
            for (int i = 0; i + 2 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldc_I4_S && Convert.ToInt32(instrs[i].Operand) == 17 && // ContextMajorVersion
                    instrs[i + 2].OpCode == OpCodes.Call && instrs[i + 2].Operand is MethodReference mr && mr.Name == "SetAttribute")
                {
                    setAttrRef = mr;
                    majorCall = instrs[i];
                    // Change major version 2 -> 3
                    instrs[i + 1].OpCode = OpCodes.Ldc_I4_3;
                    instrs[i + 1].Operand = null;
                }
                else if (instrs[i].OpCode == OpCodes.Ldc_I4_S && Convert.ToInt32(instrs[i].Operand) == 18 && // ContextMinorVersion
                         instrs[i + 2].OpCode == OpCodes.Call && instrs[i + 2].Operand is MethodReference mr2 && mr2.Name == "SetAttribute")
                {
                    // Change minor version 1 -> 0
                    instrs[i + 1].OpCode = OpCodes.Ldc_I4_0;
                    instrs[i + 1].Operand = null;
                }
            }
            if (setAttrRef == null || majorCall == null)
                throw new Exception("Could not locate SDL GL ContextMajorVersion SetAttribute in GraphicsDeviceManager.PlatformInitialize");

            // Insert Sdl.GL.SetAttribute(ContextProfileMAsl=21, SDL_GL_CONTEXT_PROFILE_ES=4)
            il.InsertBefore(majorCall, Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)21));
            il.InsertBefore(majorCall, Instruction.Create(OpCodes.Ldc_I4_4));
            il.InsertBefore(majorCall, Instruction.Create(OpCodes.Call, setAttrRef));
            if (setAttrRef.ReturnType.FullName != "System.Void")
                il.InsertBefore(majorCall, Instruction.Create(OpCodes.Pop));
        }

        // 2. MonoGame.OpenGL.GL.LoadPlatformEntryPoints(): BoundApi = RenderApi.ES (12448)
        var glType = mod.GetType("MonoGame.OpenGL.GL") ?? throw new Exception("MonoGame.OpenGL.GL not found");
        var loadPlat = glType.Methods.First(m => m.Name == "LoadPlatformEntryPoints");
        {
            bool patchedApi = false;
            foreach (var ins in loadPlat.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4 && Convert.ToInt32(ins.Operand) == 12450)
                {
                    ins.Operand = 12448; // RenderApi.ES
                    patchedApi = true;
                }
            }
            if (!patchedApi) throw new Exception("Could not patch BoundApi = RenderApi.ES");
        }

        // 3. GraphicsDevice.PlatformSetup(): handle "OpenGL ES 3.x" version string (fallback in catch -> 3.0 instead of 1.1)
        var gdType = mod.GetType("Microsoft.Xna.Framework.Graphics.GraphicsDevice")
                     ?? throw new Exception("GraphicsDevice not found");
        var platSetup = gdType.Methods.First(m => m.Name == "PlatformSetup");
        {
            var instrs = platSetup.Body.Instructions;
            var majorField = gdType.Fields.First(f => f.Name == "glMajorVersion");
            var minorField = gdType.Fields.First(f => f.Name == "glMinorVersion");
            bool patchedMajor = false, patchedMinor = false;
            for (int i = 1; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Stfld && instrs[i].Operand is FieldReference fr)
                {
                    if (fr.Name == majorField.Name && instrs[i - 1].OpCode == OpCodes.Ldc_I4_1)
                    {
                        instrs[i - 1].OpCode = OpCodes.Ldc_I4_3;
                        patchedMajor = true;
                    }
                    else if (fr.Name == minorField.Name && instrs[i - 1].OpCode == OpCodes.Ldc_I4_1)
                    {
                        instrs[i - 1].OpCode = OpCodes.Ldc_I4_0;
                        patchedMinor = true;
                    }
                }
            }
            if (!patchedMajor || !patchedMinor)
                throw new Exception("Could not patch OpenGL ES 3.0 version fallback in GraphicsDevice.PlatformSetup");
        }

        // 4. RasterizerState.PlatformApplyState(): skip GL.PolygonMode (not present in OpenGL ES)
        var rastType = mod.GetType("Microsoft.Xna.Framework.Graphics.RasterizerState")
                       ?? throw new Exception("RasterizerState not found");
        var applyState = rastType.Methods.First(m => m.Name == "PlatformApplyState");
        {
            var instrs = applyState.Body.Instructions;
            var il = applyState.Body.GetILProcessor();
            int nopped = 0;
            for (int i = 0; i + 3 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldsfld && instrs[i].Operand is FieldReference fr && fr.Name == "PolygonMode" &&
                    instrs[i + 3].OpCode == OpCodes.Callvirt)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        instrs[i + k].OpCode = OpCodes.Nop;
                        instrs[i + k].Operand = null;
                    }
                    nopped++;
                }
            }
            if (nopped != 2)
                throw new Exception($"Expected to nop 2 GL.PolygonMode calls in RasterizerState.PlatformApplyState, got {nopped}");
        }

        // 5. GraphicsDevice.PlatformClear(): avoid GL.GetError or unsupported desktop calls; already uses ClearDepthf & DepthRangef.
        Directory.CreateDirectory(Path.GetDirectoryName(outputDll)!);
        asm.Write(outputDll);
        Console.WriteLine("[MonoGame GLES3] Patched MonoGame.Framework.dll -> native OpenGL ES 3.0 (zero gl4es!) -> " + outputDll);
    }

    private static void InsertBeforeAllRetsSafe(MethodDefinition m, params Instruction[] toInsert)
    {
        // Mutates each Ret instruction in-place into toInsert[0] so all incoming branch/leave targets
        // land cleanly on our inserted code before returning.
        var il = m.Body.GetILProcessor();
        var rets = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        foreach (var ret in rets)
        {
            ret.OpCode = toInsert[0].OpCode;
            ret.Operand = toInsert[0].Operand;
            var cursor = ret;
            for (int i = 1; i < toInsert.Length; i++)
            {
                var clone = Instruction.Create(OpCodes.Nop);
                clone.OpCode = toInsert[i].OpCode;
                clone.Operand = toInsert[i].Operand;
                il.InsertAfter(cursor, clone);
                cursor = clone;
            }
            il.InsertAfter(cursor, Instruction.Create(OpCodes.Ret));
        }
    }

    private static void ReplaceWithVoidRet(MethodDefinition m)
    {
        m.Body.Instructions.Clear();
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        m.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    }

    private static void ReplaceWithBoolRet(MethodDefinition m, bool value)
    {
        m.Body.Instructions.Clear();
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        var il = m.Body.GetILProcessor();
        il.Append(Instruction.Create(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        il.Append(Instruction.Create(OpCodes.Ret));
    }

    private static void HookBoolPrefix(MethodDefinition m, MethodReference helper)
    {
        var il = m.Body.GetILProcessor();
        var origFirst = m.Body.Instructions[0];
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
    }

    private static void HookBoolPrefix1Arg(MethodDefinition m, MethodReference helper)
    {
        var il = m.Body.GetILProcessor();
        var origFirst = m.Body.Instructions[0];
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
    }

    private static void HookPlayNamed(MethodDefinition m, MethodReference helper, string fieldName, bool setCurrent, bool resetFader, bool stopPrev, bool skipIfCurrent)
    {
        var il = m.Body.GetILProcessor();
        var origFirst = m.Body.Instructions[0];
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldstr, fieldName));
        il.InsertBefore(origFirst, Instruction.Create(setCurrent ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        il.InsertBefore(origFirst, Instruction.Create(resetFader ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        il.InsertBefore(origFirst, Instruction.Create(stopPrev ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        il.InsertBefore(origFirst, Instruction.Create(skipIfCurrent ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
    }

    private static void HookStopNamed(MethodDefinition m, MethodReference helper, string fieldName)
    {
        var il = m.Body.GetILProcessor();
        var origFirst = m.Body.Instructions[0];
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldstr, fieldName));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, helper));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
    }

    private static void PatchStoryBloomDraw(ModuleDefinition mod, TypeDefinition game1, MethodDefinition drawMethod)
    {
        // Find the existing SpriteBatch.Draw(Texture2D, Rectangle, Color) call and Rectangle..ctor
        // used in PlayingGame/Menu right above Story mode, then rewrite Story's
        // spriteBatch.Draw(bloom, new Vector2(0f, 0f), Color.White) to use Rectangle(0,0,w,h).
        var instrs = drawMethod.Body.Instructions;
        MethodReference drawRectRef = null;
        MethodReference rectCtorRef = null;
        MethodReference getBackW = null;
        MethodReference getBackH = null;
        var graphicsFieldDef = game1.Fields.First(f => f.Name == "graphics");
        var bloomFieldDef = game1.Fields.First(f => f.Name == "bloom");
        FieldReference graphicsField = graphicsFieldDef;
        FieldReference bloomField = bloomFieldDef;

        foreach (var ins in instrs)
        {
            if (ins.Operand is MethodReference mr)
            {
                if (mr.Name == "Draw" && mr.Parameters.Count == 3 &&
                    mr.Parameters[1].ParameterType.Name == "Rectangle")
                    drawRectRef = mr;
                else if (mr.Name == ".ctor" && mr.DeclaringType.Name == "Rectangle" && mr.Parameters.Count == 4)
                    rectCtorRef = mr;
                else if (mr.Name == "get_PreferredBackBufferWidth")
                    getBackW = mr;
                else if (mr.Name == "get_PreferredBackBufferHeight")
                    getBackH = mr;
            }
        }

        if (drawRectRef == null || rectCtorRef == null || getBackW == null || getBackH == null)
            throw new Exception("Could not locate SpriteBatch.Draw(Texture2D, Rectangle, Color) references in Game1.Draw");

        int patched = 0;
        var il = drawMethod.Body.GetILProcessor();
        for (int i = 0; i + 5 < instrs.Count; i++)
        {
            // Pattern: (ldsfld|ldfld) bloom; ldc.r4 0; ldc.r4 0; newobj Vector2..ctor; call Color.get_White; callvirt SpriteBatch.Draw(Tex, Vec2, Color)
            if ((instrs[i].OpCode == OpCodes.Ldsfld || instrs[i].OpCode == OpCodes.Ldfld) &&
                instrs[i].Operand is FieldReference fr && fr.Name == bloomField.Name &&
                instrs[i + 1].OpCode == OpCodes.Ldc_R4 &&
                instrs[i + 2].OpCode == OpCodes.Ldc_R4 &&
                instrs[i + 3].OpCode == OpCodes.Newobj &&
                instrs[i + 3].Operand is MethodReference v2 && v2.DeclaringType.Name == "Vector2" &&
                instrs[i + 5].OpCode == OpCodes.Callvirt &&
                instrs[i + 5].Operand is MethodReference dmr && dmr.Name == "Draw" && dmr.Parameters[1].ParameterType.Name == "Vector2")
            {
                var vec0 = instrs[i + 1];
                var vec1 = instrs[i + 2];
                var vecCtor = instrs[i + 3];
                var drawCall = instrs[i + 5];

                il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldc_I4_0));
                if (graphicsFieldDef.IsStatic)
                {
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldsfld, graphicsField));
                }
                else
                {
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldfld, graphicsField));
                }
                il.InsertBefore(vec0, Instruction.Create(OpCodes.Callvirt, getBackW));
                if (graphicsFieldDef.IsStatic)
                {
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldsfld, graphicsField));
                }
                else
                {
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(vec0, Instruction.Create(OpCodes.Ldfld, graphicsField));
                }
                il.InsertBefore(vec0, Instruction.Create(OpCodes.Callvirt, getBackH));
                il.InsertBefore(vec0, Instruction.Create(OpCodes.Newobj, rectCtorRef));

                il.Remove(vec0);
                il.Remove(vec1);
                il.Remove(vecCtor);
                drawCall.Operand = drawRectRef;
                patched++;
                break;
            }
        }
        if (patched != 1)
            throw new Exception($"Expected to patch 1 Story bloom draw call in Game1.Draw, patched {patched}");
    }

    private static void PatchWorldManagerBuildingCull(ModuleDefinition mod, MethodReference isOffscreenHelper)
    {
        var wmType = mod.GetType("TerrorOfHemasaurus.WorldManager") ?? throw new Exception("WorldManager not found");
        var bldgType = mod.GetType("TerrorOfHemasaurus.Building") ?? throw new Exception("Building not found");
        var camType = mod.GetType("TerrorOfHemasaurus.Camera") ?? throw new Exception("Camera not found");
        var overlayType = mod.GetType("TerrorOfHemasaurus.Overlay") ?? throw new Exception("Overlay not found");

        var drawMethod = wmType.Methods.First(m => m.Name == "Draw" && m.Parameters.Count == 1);
        var fXPos = bldgType.Fields.First(f => f.Name == "xPos");
        var fBlockWidth = bldgType.Fields.First(f => f.Name == "BlockWidth");
        var fCamPos = camType.Fields.First(f => f.Name == "position");
        var fScreenCenter = camType.Fields.First(f => f.Name == "ScreenCenter");
        var fPixelWidth = overlayType.Fields.First(f => f.Name == "PixelWidth");
        var vec2Type = fCamPos.FieldType.Resolve();
        var fVecX = mod.ImportReference(vec2Type.Fields.First(f => f.Name == "X"));

        var instrs = drawMethod.Body.Instructions;
        var il = drawMethod.Body.GetILProcessor();

        // Locate the second foreach (Building building2 in Builder.buildings) loop:
        // Look for: call Enumerator::get_Current -> stloc V_bldg -> ldloc V_bldg -> ldfld Building::blocks
        int blocksIdx = -1;
        for (int i = 2; i < instrs.Count; i++)
        {
            if (instrs[i].OpCode == OpCodes.Ldfld && instrs[i].Operand is FieldReference fr &&
                fr.DeclaringType.Name == "Building" && fr.Name == "blocks")
            {
                blocksIdx = i;
                break;
            }
        }
        if (blocksIdx < 0)
            throw new Exception("Could not find Building::blocks in WorldManager.Draw");

        Instruction ldfldBlocks = instrs[blocksIdx];

        // Find the matching outer loop continuation label:
        // After the inner try/finally (for blocks enumerator), the next instruction is
        // ldloca <outerEnum>; call Enumerator<Building>::MoveNext; brtrue <loopStart>.
        Instruction outerMoveNextStart = null;
        for (int i = blocksIdx + 1; i + 1 < instrs.Count; i++)
        {
            if ((instrs[i].OpCode == OpCodes.Ldloca || instrs[i].OpCode == OpCodes.Ldloca_S) &&
                instrs[i + 1].OpCode == OpCodes.Call &&
                instrs[i + 1].Operand is MethodReference mr &&
                mr.Name == "MoveNext" &&
                mr.DeclaringType.FullName.Contains("<TerrorOfHemasaurus.Building>"))
            {
                outerMoveNextStart = instrs[i];
                break;
            }
        }
        if (outerMoveNextStart == null)
            throw new Exception("Could not find outer Building Enumerator::MoveNext in WorldManager.Draw");

        // Stack right before `ldfld Building::blocks` has `[Building]`.
        // Store it into a local, check IsBuildingOffscreen(...), jump to outer MoveNext if offscreen,
        // otherwise push Building back onto the stack for `ldfld Building::blocks`.
        var bldgLocal = new VariableDefinition(bldgType);
        drawMethod.Body.Variables.Add(bldgLocal);
        drawMethod.Body.InitLocals = true;

        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Stloc, bldgLocal));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldloc, bldgLocal));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldfld, fXPos));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldloc, bldgLocal));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldfld, fBlockWidth));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldsflda, fCamPos));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldfld, fVecX));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldsflda, fScreenCenter));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldfld, fVecX));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Add));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldsfld, fPixelWidth));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Call, isOffscreenHelper));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Brtrue, outerMoveNextStart));
        il.InsertBefore(ldfldBlocks, Instruction.Create(OpCodes.Ldloc, bldgLocal));
    }

    private static void PatchAmbientObjectCull(ModuleDefinition mod, MethodReference isOffscreenXHelper)
    {
        var ambType = mod.GetType("TerrorOfHemasaurus.AmbientObject") ?? throw new Exception("AmbientObject not found");
        var spriteType = mod.GetType("TerrorOfHemasaurus.Sprite") ?? throw new Exception("Sprite not found");
        var camType = mod.GetType("TerrorOfHemasaurus.Camera") ?? throw new Exception("Camera not found");
        var overlayType = mod.GetType("TerrorOfHemasaurus.Overlay") ?? throw new Exception("Overlay not found");

        var fExpired = ambType.Fields.First(f => f.Name == "expired");
        var fSprite = ambType.Fields.First(f => f.Name == "sprite");
        var fWorldLoc = spriteType.Fields.First(f => f.Name == "worldLocation");
        var fCamPos = camType.Fields.First(f => f.Name == "position");
        var fScreenCenter = camType.Fields.First(f => f.Name == "ScreenCenter");
        var fPixelWidth = overlayType.Fields.First(f => f.Name == "PixelWidth");
        var fVecX = mod.ImportReference(fCamPos.FieldType.Resolve().Fields.First(f => f.Name == "X"));

        foreach (string mName in new[] { "Draw", "DrawLights" })
        {
            var m = ambType.Methods.First(x => x.Name == mName && x.Parameters.Count == 1);
            var il = m.Body.GetILProcessor();
            var origFirst = m.Body.Instructions[0];
            var retInst = Instruction.Create(OpCodes.Ret);

            // if (this.expired) return;
            // if (this.sprite != null && PortPatches.IsPointOffscreenX(this.sprite.worldLocation.X,
            //     Camera.position.X + Camera.ScreenCenter.X, Overlay.PixelWidth)) return;
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fExpired));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, retInst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fSprite));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fSprite));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldflda, fWorldLoc));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldsflda, fCamPos));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldsflda, fScreenCenter));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Add));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldsfld, fPixelWidth));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, isOffscreenXHelper));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, retInst);
        }
    }

    private static void PatchSleepingBuildingBlockSkip(ModuleDefinition mod)
    {
        var bbType = mod.GetType("TerrorOfHemasaurus.BuildingBlock") ?? throw new Exception("BuildingBlock not found");
        var spriteType = mod.GetType("TerrorOfHemasaurus.Sprite") ?? throw new Exception("Sprite not found");
        var wmType = mod.GetType("TerrorOfHemasaurus.WorldManager") ?? throw new Exception("WorldManager not found");

        var upd = bbType.Methods.First(m => m.Name == "Update" && m.Parameters.Count == 1);
        var fExpired = bbType.Fields.First(f => f.Name == "Expired");
        var fBody = bbType.Fields.First(f => f.Name == "body");
        var fOnFire = bbType.Fields.First(f => f.Name == "onFire");
        var fShake = bbType.Fields.First(f => f.Name == "shakeTimer");
        var fSpot = bbType.Fields.First(f => f.Name == "SpotLightLoaded");
        var fHp = bbType.Fields.First(f => f.Name == "HitPoints");
        var fMaxHp = bbType.Fields.First(f => f.Name == "MaxHitPoints");
        var fSprite = bbType.Fields.First(f => f.Name == "blockSprite");
        var fCurFrame = spriteType.Fields.First(f => f.Name == "currentFrame");
        var fWorldTimer = wmType.Fields.First(f => f.Name == "WorldTimer");

        var bodyTypeDef = fBody.FieldType.Resolve();
        var getAwake = mod.ImportReference(bodyTypeDef.Properties.First(p => p.Name == "Awake").GetMethod);

        // Insert fast-skip at the very top of BuildingBlock.Update(GameTime):
        // if (!Expired && body != null && !body.Awake && !onFire && shakeTimer <= 0f &&
        //     !SpotLightLoaded && HitPoints >= MaxHitPoints && blockSprite != null &&
        //     blockSprite.currentFrame == 0 && WorldManager.WorldTimer > 6f)
        //     return;
        var il = upd.Body.GetILProcessor();
        var origFirst = upd.Body.Instructions[0];

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fExpired));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldsfld, fWorldTimer));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_R4, 6.0f));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ble_Un, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fOnFire));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fShake));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_R4, 0.0f));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Bgt_Un, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fSpot));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fHp));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fMaxHp));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Blt_Un, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fSprite));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fSprite));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fCurFrame));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fBody));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fBody));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Callvirt, getAwake));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
    }

    private static void PatchPeopleManagerZeroAllocSort(ModuleDefinition mod)
    {
        var pmType = mod.GetType("TerrorOfHemasaurus.PeopleManager") ?? throw new Exception("PeopleManager not found");
        var personType = mod.GetType("TerrorOfHemasaurus.Person") ?? throw new Exception("Person not found");
        var spriteType = mod.GetType("TerrorOfHemasaurus.Sprite") ?? throw new Exception("Sprite not found");

        var fPersonList = pmType.Fields.First(f => f.Name == "personList");
        var fWorldLoc = spriteType.Fields.First(f => f.Name == "worldLocation");
        var fVecY = mod.ImportReference(fWorldLoc.FieldType.Resolve().Fields.First(f => f.Name == "Y"));

        var listGit = (GenericInstanceType)fPersonList.FieldType;
        var listDef = listGit.Resolve();

        MethodReference MakeListMethod(string name, int paramCount)
        {
            var md = listDef.Methods.First(m => m.Name == name && m.Parameters.Count == paramCount);
            var mr = new MethodReference(md.Name, md.ReturnType, listGit)
            {
                HasThis = md.HasThis,
                ExplicitThis = md.ExplicitThis,
                CallingConvention = md.CallingConvention
            };
            foreach (var p in md.Parameters)
                mr.Parameters.Add(new ParameterDefinition(p.ParameterType));
            return mod.ImportReference(mr);
        }

        var mGetCount = MakeListMethod("get_Count", 0);
        var mGetItem = MakeListMethod("get_Item", 1);
        var mSetItem = MakeListMethod("set_Item", 2);

        // Emit PeopleManager.SortPersonListInPlace():
        // Stable O(N) insertion sort directly on PeopleManager.personList (0 bytes allocated!)
        var sortMethod = new MethodDefinition(
            "SortPersonListInPlace",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        pmType.Methods.Add(sortMethod);

        var vList = new VariableDefinition(fPersonList.FieldType);
        var vCount = new VariableDefinition(mod.TypeSystem.Int32);
        var vI = new VariableDefinition(mod.TypeSystem.Int32);
        var vJ = new VariableDefinition(mod.TypeSystem.Int32);
        var vKey = new VariableDefinition(personType);
        var vKeyY = new VariableDefinition(mod.TypeSystem.Single);
        var vCand = new VariableDefinition(personType);
        sortMethod.Body.Variables.Add(vList);
        sortMethod.Body.Variables.Add(vCount);
        sortMethod.Body.Variables.Add(vI);
        sortMethod.Body.Variables.Add(vJ);
        sortMethod.Body.Variables.Add(vKey);
        sortMethod.Body.Variables.Add(vKeyY);
        sortMethod.Body.Variables.Add(vCand);
        sortMethod.Body.InitLocals = true;

        var sil = sortMethod.Body.GetILProcessor();
        var lblOuterCond = Instruction.Create(OpCodes.Ldloc, vI);
        var lblOuterBody = Instruction.Create(OpCodes.Ldloc, vList);
        var lblInnerCond = Instruction.Create(OpCodes.Ldloc, vJ);
        var lblInnerDone = Instruction.Create(OpCodes.Ldloc, vList);
        var lblRet = Instruction.Create(OpCodes.Ret);

        // list = PeopleManager.personList; count = list.Count; i = 1; goto outerCond;
        sil.Append(Instruction.Create(OpCodes.Ldsfld, fPersonList));
        sil.Append(Instruction.Create(OpCodes.Stloc, vList));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vList));
        sil.Append(Instruction.Create(OpCodes.Callvirt, mGetCount));
        sil.Append(Instruction.Create(OpCodes.Stloc, vCount));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Stloc, vI));
        sil.Append(Instruction.Create(OpCodes.Br, lblOuterCond));

        // outerBody:
        // key = list[i]; keyY = key.worldLocation.Y; j = i - 1;
        sil.Append(lblOuterBody);
        sil.Append(Instruction.Create(OpCodes.Ldloc, vI));
        sil.Append(Instruction.Create(OpCodes.Callvirt, mGetItem));
        sil.Append(Instruction.Create(OpCodes.Stloc, vKey));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vKey));
        sil.Append(Instruction.Create(OpCodes.Ldflda, fWorldLoc));
        sil.Append(Instruction.Create(OpCodes.Ldfld, fVecY));
        sil.Append(Instruction.Create(OpCodes.Stloc, vKeyY));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vI));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Sub));
        sil.Append(Instruction.Create(OpCodes.Stloc, vJ));

        // innerCond: if (j < 0) goto innerDone; cand = list[j]; if (cand.worldLocation.Y <= keyY) goto innerDone;
        sil.Append(lblInnerCond);
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_0));
        sil.Append(Instruction.Create(OpCodes.Blt, lblInnerDone));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vList));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vJ));
        sil.Append(Instruction.Create(OpCodes.Callvirt, mGetItem));
        sil.Append(Instruction.Create(OpCodes.Stloc, vCand));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vCand));
        sil.Append(Instruction.Create(OpCodes.Ldflda, fWorldLoc));
        sil.Append(Instruction.Create(OpCodes.Ldfld, fVecY));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vKeyY));
        sil.Append(Instruction.Create(OpCodes.Ble_Un, lblInnerDone));

        // list[j + 1] = cand; j--; goto innerCond;
        sil.Append(Instruction.Create(OpCodes.Ldloc, vList));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vJ));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Add));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vCand));
        sil.Append(Instruction.Create(OpCodes.Callvirt, mSetItem));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vJ));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Sub));
        sil.Append(Instruction.Create(OpCodes.Stloc, vJ));
        sil.Append(Instruction.Create(OpCodes.Br, lblInnerCond));

        // innerDone: list[j + 1] = key; i++;
        sil.Append(lblInnerDone);
        sil.Append(Instruction.Create(OpCodes.Ldloc, vJ));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Add));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vKey));
        sil.Append(Instruction.Create(OpCodes.Callvirt, mSetItem));
        sil.Append(Instruction.Create(OpCodes.Ldloc, vI));
        sil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        sil.Append(Instruction.Create(OpCodes.Add));
        sil.Append(Instruction.Create(OpCodes.Stloc, vI));

        // outerCond: if (i < count) goto outerBody; ret;
        sil.Append(lblOuterCond);
        sil.Append(Instruction.Create(OpCodes.Ldloc, vCount));
        sil.Append(Instruction.Create(OpCodes.Blt, lblOuterBody));
        sil.Append(lblRet);

        // Replace `personList = personList.OrderBy(...).ToList();` in PeopleManager.Update & ForceSortPeople
        int replaced = 0;
        foreach (string mName in new[] { "Update", "ForceSortPeople" })
        {
            var m = pmType.Methods.FirstOrDefault(x => x.Name == mName);
            if (m == null) continue;
            var instrs = m.Body.Instructions;
            var il = m.Body.GetILProcessor();

            // Find: ldsfld personList ... call OrderBy ... call ToList ... stsfld personList
            int startIdx = -1, endIdx = -1;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldsfld && instrs[i].Operand is FieldReference fr && fr.Name == "personList")
                {
                    // Search forward up to 15 instructions for stsfld personList after OrderBy/ToList
                    bool sawOrderBy = false, sawToList = false;
                    for (int k = i + 1; k < Math.Min(instrs.Count, i + 18); k++)
                    {
                        if (instrs[k].Operand is MethodReference mr)
                        {
                            if (mr.Name == "OrderBy") sawOrderBy = true;
                            if (mr.Name == "ToList") sawToList = true;
                        }
                        if (sawOrderBy && sawToList && instrs[k].OpCode == OpCodes.Stsfld &&
                            instrs[k].Operand is FieldReference sfr && sfr.Name == "personList")
                        {
                            startIdx = i;
                            endIdx = k;
                            break;
                        }
                    }
                    if (startIdx >= 0) break;
                }
            }
            if (startIdx >= 0)
            {
                instrs[startIdx].OpCode = OpCodes.Call;
                instrs[startIdx].Operand = sortMethod;
                for (int k = startIdx + 1; k <= endIdx; k++)
                {
                    instrs[k].OpCode = OpCodes.Nop;
                    instrs[k].Operand = null;
                }
                replaced++;
            }
        }
        if (replaced == 0)
            throw new Exception("Could not locate personList.OrderBy(...).ToList() in PeopleManager");
    }

    private static void ExpandShortBranches(MethodBody body)
    {
        foreach (var ins in body.Instructions)
        {
            if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
            else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
            else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
            else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
            else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
            else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
            else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
            else if (ins.OpCode == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
            else if (ins.OpCode == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
            else if (ins.OpCode == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
            else if (ins.OpCode == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
            else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
            else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
            else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
        }
    }

    private static void PatchGame1DistortionSkip(ModuleDefinition mod, FieldReference optDistField)
    {
        var distMgr = mod.GetType("TerrorOfHemasaurus.DistortionManager") ?? throw new Exception("DistortionManager not found");
        var distEmit = mod.GetType("TerrorOfHemasaurus.DistortionEmitter") ?? throw new Exception("DistortionEmitter not found");
        var effMgr = mod.GetType("TerrorOfHemasaurus.EffectManager") ?? throw new Exception("EffectManager not found");
        var partMgr = mod.GetType("TerrorOfHemasaurus.ParticleManager") ?? throw new Exception("ParticleManager not found");
        var game1 = mod.GetType("TerrorOfHemasaurus.Game1") ?? throw new Exception("Game1 not found");

        var fRenderDist = distMgr.Fields.First(f => f.Name == "RenderDistortion");
        var fDistortions = distMgr.Fields.First(f => f.Name == "distortions");
        var fEmitActive = distEmit.Fields.First(f => f.Name == "active");
        var fRain = effMgr.Fields.First(f => f.Name == "rainParticles");
        var fHighDist = partMgr.Fields.First(f => f.Name == "highestEnabledIndexDistortion");

        MethodReference MakeGenericListMethod(FieldDefinition listField, string methodName, int paramCount)
        {
            var git = (GenericInstanceType)listField.FieldType;
            var md = git.Resolve().Methods.First(m => m.Name == methodName && m.Parameters.Count == paramCount);
            var mr = new MethodReference(md.Name, md.ReturnType, git)
            {
                HasThis = md.HasThis,
                ExplicitThis = md.ExplicitThis,
                CallingConvention = md.CallingConvention
            };
            foreach (var p in md.Parameters)
                mr.Parameters.Add(new ParameterDefinition(p.ParameterType));
            return mod.ImportReference(mr);
        }

        var mRainCount = MakeGenericListMethod(fRain, "get_Count", 0);
        var mDistCount = MakeGenericListMethod(fDistortions, "get_Count", 0);
        var mDistItem = MakeGenericListMethod(fDistortions, "get_Item", 1);

        // Emit native zero-reflection DistortionManager.HasActiveDistortion() -> bool
        var hasDistMethod = new MethodDefinition(
            "HasActiveDistortion",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Boolean);
        distMgr.Methods.Add(hasDistMethod);

        var vList = new VariableDefinition(fDistortions.FieldType);
        var vCount = new VariableDefinition(mod.TypeSystem.Int32);
        var vI = new VariableDefinition(mod.TypeSystem.Int32);
        hasDistMethod.Body.Variables.Add(vList);
        hasDistMethod.Body.Variables.Add(vCount);
        hasDistMethod.Body.Variables.Add(vI);
        hasDistMethod.Body.InitLocals = true;

        var dil = hasDistMethod.Body.GetILProcessor();
        var lblRetTrue = Instruction.Create(OpCodes.Ldc_I4_1);
        var lblRetFalse = Instruction.Create(OpCodes.Ldc_I4_0);
        var lblLoopCond = Instruction.Create(OpCodes.Ldloc, vI);
        var lblLoopBody = Instruction.Create(OpCodes.Ldloc, vList);

        // if (!PortConfig.OptDistortionSkip) return true;
        dil.Append(Instruction.Create(OpCodes.Ldsfld, optDistField));
        dil.Append(Instruction.Create(OpCodes.Brfalse, lblRetTrue));

        // if (EffectManager.rainParticles.Count > 0) return true;
        dil.Append(Instruction.Create(OpCodes.Ldsfld, fRain));
        dil.Append(Instruction.Create(OpCodes.Callvirt, mRainCount));
        dil.Append(Instruction.Create(OpCodes.Ldc_I4_0));
        dil.Append(Instruction.Create(OpCodes.Bgt, lblRetTrue));

        // if (!DistortionManager.RenderDistortion) return false;
        dil.Append(Instruction.Create(OpCodes.Ldsfld, fRenderDist));
        dil.Append(Instruction.Create(OpCodes.Brfalse, lblRetFalse));

        // if (ParticleManager.highestEnabledIndexDistortion > 1) return true;
        dil.Append(Instruction.Create(OpCodes.Ldsfld, fHighDist));
        dil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        dil.Append(Instruction.Create(OpCodes.Bgt, lblRetTrue));

        // list = distortions; count = list.Count; i = 0; goto cond;
        dil.Append(Instruction.Create(OpCodes.Ldsfld, fDistortions));
        dil.Append(Instruction.Create(OpCodes.Stloc, vList));
        dil.Append(Instruction.Create(OpCodes.Ldloc, vList));
        dil.Append(Instruction.Create(OpCodes.Callvirt, mDistCount));
        dil.Append(Instruction.Create(OpCodes.Stloc, vCount));
        dil.Append(Instruction.Create(OpCodes.Ldc_I4_0));
        dil.Append(Instruction.Create(OpCodes.Stloc, vI));
        dil.Append(Instruction.Create(OpCodes.Br, lblLoopCond));

        // body: if (list[i].active) return true; i++;
        dil.Append(lblLoopBody);
        dil.Append(Instruction.Create(OpCodes.Ldloc, vI));
        dil.Append(Instruction.Create(OpCodes.Callvirt, mDistItem));
        dil.Append(Instruction.Create(OpCodes.Ldfld, fEmitActive));
        dil.Append(Instruction.Create(OpCodes.Brtrue, lblRetTrue));
        dil.Append(Instruction.Create(OpCodes.Ldloc, vI));
        dil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        dil.Append(Instruction.Create(OpCodes.Add));
        dil.Append(Instruction.Create(OpCodes.Stloc, vI));

        // cond: if (i < count) goto body;
        dil.Append(lblLoopCond);
        dil.Append(Instruction.Create(OpCodes.Ldloc, vCount));
        dil.Append(Instruction.Create(OpCodes.Blt, lblLoopBody));

        dil.Append(lblRetFalse);
        dil.Append(Instruction.Create(OpCodes.Ret));
        dil.Append(lblRetTrue);
        dil.Append(Instruction.Create(OpCodes.Ret));

        // Now patch Game1.Draw (GameState.PlayingGame branch):
        var draw = game1.Methods.First(m => m.Name == "Draw" && m.Parameters.Count == 1);
        ExpandShortBranches(draw.Body);
        var instrs = draw.Body.Instructions;
        var il = draw.Body.GetILProcessor();

        var fCombined = game1.Fields.First(f => f.Name == "combinedTarget");
        var fCombined2 = game1.Fields.First(f => f.Name == "combinedTarget2");

        // Locate the PlayingGame FBO chain:
        // 1) ldarg.0; call get_GraphicsDevice; ldsfld distortionTarget; callvirt SetRenderTarget
        // 2) ldarg.0; call get_GraphicsDevice; ldsfld combinedTarget;   callvirt SetRenderTarget
        // 3) ldarg.0; call get_GraphicsDevice; ldsfld combinedTarget2;  callvirt SetRenderTarget
        // 4) ldarg.0; call get_GraphicsDevice; ldnull;                  callvirt SetRenderTarget
        // 5) ldsfld combinedTarget2 (first load after step 4, inside spriteBatch.Draw)
        int idxDistRt = -1, idxCombRt = -1, idxComb2Rt = -1, idxNullRt = -1, idxDrawComb2 = -1;
        for (int i = 2; i + 1 < instrs.Count; i++)
        {
            if (instrs[i + 1].OpCode == OpCodes.Callvirt &&
                instrs[i + 1].Operand is MethodReference mr && mr.Name == "SetRenderTarget" &&
                instrs[i - 2].OpCode == OpCodes.Ldarg_0)
            {
                if (idxDistRt < 0 && instrs[i].OpCode == OpCodes.Ldsfld &&
                    instrs[i].Operand is FieldReference fr1 && fr1.Name == "distortionTarget")
                {
                    idxDistRt = i - 2;
                }
                else if (idxDistRt >= 0 && idxCombRt < 0 && instrs[i].OpCode == OpCodes.Ldsfld &&
                    instrs[i].Operand is FieldReference fr2 && fr2.Name == "combinedTarget")
                {
                    idxCombRt = i - 2;
                }
                else if (idxCombRt >= 0 && idxComb2Rt < 0 && instrs[i].OpCode == OpCodes.Ldsfld &&
                    instrs[i].Operand is FieldReference fr3 && fr3.Name == "combinedTarget2")
                {
                    idxComb2Rt = i - 2;
                }
                else if (idxComb2Rt >= 0 && idxNullRt < 0 && instrs[i].OpCode == OpCodes.Ldnull)
                {
                    idxNullRt = i - 2;
                    break;
                }
            }
        }
        if (idxNullRt >= 0)
        {
            for (int i = idxNullRt + 4; i < Math.Min(instrs.Count, idxNullRt + 40); i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldsfld &&
                    instrs[i].Operand is FieldReference fr && fr.Name == "combinedTarget2")
                {
                    idxDrawComb2 = i;
                    break;
                }
            }
        }
        if (idxDistRt < 0 || idxCombRt < 0 || idxComb2Rt < 0 || idxNullRt < 0 || idxDrawComb2 < 0)
            throw new Exception($"Could not locate PlayingGame distortion FBO chain in Game1.Draw ({idxDistRt},{idxCombRt},{idxComb2Rt},{idxNullRt},{idxDrawComb2})");

        var vHasDist = new VariableDefinition(mod.TypeSystem.Boolean);
        draw.Body.Variables.Add(vHasDist);
        draw.Body.InitLocals = true;

        var instDistStart = instrs[idxDistRt];
        var instCombStart = instrs[idxCombRt];
        var instComb2Start = instrs[idxComb2Rt];
        var instNullStart = instrs[idxNullRt];
        var instDrawComb2 = instrs[idxDrawComb2];
        var instAfterDrawComb2 = instrs[idxDrawComb2 + 1];

        // 1) Before SetRenderTarget(distortionTarget): vHasDist = HasActiveDistortion(); if (!vHasDist) goto instCombStart;
        //    Redirect any existing branches targeting instDistStart to our first inserted instruction!
        var firstDistCheck = Instruction.Create(OpCodes.Call, hasDistMethod);
        foreach (var ins in instrs)
        {
            if (ins.Operand == instDistStart) ins.Operand = firstDistCheck;
            else if (ins.Operand is Instruction[] arr)
            {
                for (int k = 0; k < arr.Length; k++)
                    if (arr[k] == instDistStart) arr[k] = firstDistCheck;
            }
        }
        il.InsertBefore(instDistStart, firstDistCheck);
        il.InsertBefore(instDistStart, Instruction.Create(OpCodes.Stloc, vHasDist));
        il.InsertBefore(instDistStart, Instruction.Create(OpCodes.Ldloc, vHasDist));
        il.InsertBefore(instDistStart, Instruction.Create(OpCodes.Brfalse, instCombStart));

        // 2) Before SetRenderTarget(combinedTarget2): if (!vHasDist) goto instNullStart;
        var firstComb2Check = Instruction.Create(OpCodes.Ldloc, vHasDist);
        foreach (var ins in instrs)
        {
            if (ins.Operand == instComb2Start) ins.Operand = firstComb2Check;
            else if (ins.Operand is Instruction[] arr)
            {
                for (int k = 0; k < arr.Length; k++)
                    if (arr[k] == instComb2Start) arr[k] = firstComb2Check;
            }
        }
        il.InsertBefore(instComb2Start, firstComb2Check);
        il.InsertBefore(instComb2Start, Instruction.Create(OpCodes.Brfalse, instNullStart));

        // 3) At Draw(combinedTarget2, ...): load vHasDist ? combinedTarget2 : combinedTarget
        var lblLoadComb2 = Instruction.Create(OpCodes.Ldsfld, fCombined2);
        instDrawComb2.OpCode = OpCodes.Ldloc;
        instDrawComb2.Operand = vHasDist;
        il.InsertAfter(instDrawComb2, lblLoadComb2);
        il.InsertBefore(lblLoadComb2, Instruction.Create(OpCodes.Brtrue, lblLoadComb2));
        il.InsertBefore(lblLoadComb2, Instruction.Create(OpCodes.Ldsfld, fCombined));
        il.InsertBefore(lblLoadComb2, Instruction.Create(OpCodes.Br, instAfterDrawComb2));
    }

    private static void PatchAudioFloodThrottle(ModuleDefinition mod, MethodReference canPlaySfx)
    {
        var audioMgr = mod.GetType("TerrorOfHemasaurus.AudioManager") ?? throw new Exception("AudioManager not found");
        int patched = 0;
        foreach (var m in audioMgr.Methods)
        {
            int bucket = -1, minMs = 0;
            if (m.Name == "PlayRandomExplosion") { bucket = 0; minMs = 40; }
            else if (m.Name == "PlayPeopleScream") { bucket = 1; minMs = 60; }
            else continue;

            ExpandShortBranches(m.Body);
            var il = m.Body.GetILProcessor();
            var origFirst = m.Body.Instructions[0];
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4, bucket));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_I4, minMs));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, canPlaySfx));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
            patched++;
        }
        if (patched < 3)
            throw new Exception($"Expected >= 3 AudioManager throttle patches, got {patched}");
    }

    private static void PatchExtraCullingAndZeroAlloc(ModuleDefinition mod, MethodReference isOffscreenXHelper)
    {
        var camType = mod.GetType("TerrorOfHemasaurus.Camera") ?? throw new Exception("Camera not found");
        var ovType = mod.GetType("TerrorOfHemasaurus.Overlay") ?? throw new Exception("Overlay not found");
        var wmType = mod.GetType("TerrorOfHemasaurus.WorldManager") ?? throw new Exception("WorldManager not found");
        var aoType = mod.GetType("TerrorOfHemasaurus.AmbientObject") ?? throw new Exception("AmbientObject not found");
        var pmType = mod.GetType("TerrorOfHemasaurus.PeopleManager") ?? throw new Exception("PeopleManager not found");
        var spriteType = mod.GetType("TerrorOfHemasaurus.Sprite") ?? throw new Exception("Sprite not found");
        var mmType = mod.GetType("TerrorOfHemasaurus.MonsterManager") ?? throw new Exception("MonsterManager not found");

        var fCamPos = camType.Fields.First(f => f.Name == "position");
        var fScreenCenter = camType.Fields.First(f => f.Name == "ScreenCenter");
        var fPixelWidth = ovType.Fields.First(f => f.Name == "PixelWidth");
        var fWorldLoc = spriteType.Fields.First(f => f.Name == "worldLocation");
        var fVecX = mod.ImportReference(fWorldLoc.FieldType.Resolve().Fields.First(f => f.Name == "X"));
        var fWorldTimer = wmType.Fields.First(f => f.Name == "WorldTimer");

        // 13a. AmbientObject.Update(GameTime): fast-skip untouched sleeping physics objects after WorldTimer > 6f
        {
            var aoUpd = aoType.Methods.First(m => m.Name == "Update" && m.Parameters.Count == 1);
            ExpandShortBranches(aoUpd.Body);
            var fExp = aoType.Fields.First(f => f.Name == "expired");
            var fPhys = aoType.Fields.First(f => f.Name == "PhysicsEnabled");
            var fHit = aoType.Fields.First(f => f.Name == "beenHit");
            var fBody = aoType.Fields.First(f => f.Name == "body");
            var getAwake = mod.ImportReference(fBody.FieldType.Resolve().Properties.First(p => p.Name == "Awake").GetMethod);

            var il = aoUpd.Body.GetILProcessor();
            var origFirst = aoUpd.Body.Instructions[0];
            // if (!expired && PhysicsEnabled && !beenHit && WorldTimer > 6f && body != null && !body.Awake) return;
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fExp));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fPhys));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fHit));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldsfld, fWorldTimer));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldc_R4, 6.0f));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ble_Un, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fBody));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brfalse, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ldfld, fBody));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Callvirt, getAwake));
            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Brtrue, origFirst));

            il.InsertBefore(origFirst, Instruction.Create(OpCodes.Ret));
        }

        // 13b. WorldManager.DrawBackgroundAndTiles: cull off-screen road tiles (300 draws -> ~30!)
        {
            var dbt = wmType.Methods.First(m => m.Name == "DrawBackgroundAndTiles" && m.Parameters.Count == 1);
            ExpandShortBranches(dbt.Body);
            var instrs = dbt.Body.Instructions;
            var il = dbt.Body.GetILProcessor();

            // Find the loop body start (first ldarg.0 loading spriteBatch before ldsfld Game1.tiles)
            // and loop increment (ldloc.0; ldc.i4.1; add; stloc.0)
            int bodyStartIdx = -1, incIdx = -1;
            for (int i = 0; i + 1 < instrs.Count; i++)
            {
                if (bodyStartIdx < 0 && instrs[i].OpCode == OpCodes.Ldarg_0 &&
                    instrs[i + 1].OpCode == OpCodes.Ldsfld &&
                    instrs[i + 1].Operand is FieldReference fr && fr.Name == "tiles")
                {
                    bodyStartIdx = i;
                }
                if (bodyStartIdx >= 0 && i + 3 < instrs.Count &&
                    instrs[i].OpCode == OpCodes.Ldloc_0 &&
                    instrs[i + 1].OpCode == OpCodes.Ldc_I4_1 &&
                    instrs[i + 2].OpCode == OpCodes.Add &&
                    instrs[i + 3].OpCode == OpCodes.Stloc_0)
                {
                    incIdx = i;
                    break;
                }
            }
            if (bodyStartIdx < 0 || incIdx < 0)
                throw new Exception($"Could not locate tile loop in DrawBackgroundAndTiles ({bodyStartIdx},{incIdx})");

            var bodyStart = instrs[bodyStartIdx];
            var incStart = instrs[incIdx];

            // Compute tile world X = (float)(64 * (i - 50) + 2000) and skip if off-screen
            var firstCheck = Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)64);
            foreach (var ins in instrs)
            {
                if (ins.Operand == bodyStart) ins.Operand = firstCheck;
            }
            il.InsertBefore(bodyStart, firstCheck);
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldloc_0));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)50));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Sub));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Mul));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldc_I4, 2000));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Add));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Conv_R4));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldsflda, fCamPos));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldsflda, fScreenCenter));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Add));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Ldsfld, fPixelWidth));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Call, isOffscreenXHelper));
            il.InsertBefore(bodyStart, Instruction.Create(OpCodes.Brtrue, incStart));
        }

        // 13c. PeopleManager.DrawCorpses / Draw / reDrawPeopleLayer: cull off-screen people
        foreach (string mName in new[] { "DrawCorpses", "Draw", "reDrawPeopleLayer" })
        {
            var m = pmType.Methods.First(x => x.Name == mName && x.Parameters.Count == 1);
            ExpandShortBranches(m.Body);
            var instrs = m.Body.Instructions;
            var il = m.Body.GetILProcessor();

            // Pattern inside foreach: ldloc.1 (person); ldarg.0 (spriteBatch); callvirt Sprite::Draw
            // Next instruction is MoveNext head (ldloca.s 0)
            int drawCallIdx = -1, moveNextIdx = -1;
            for (int i = 2; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Callvirt &&
                    instrs[i].Operand is MethodReference mr && mr.Name == "Draw" &&
                    instrs[i - 1].OpCode == OpCodes.Ldarg_0 &&
                    instrs[i - 2].OpCode == OpCodes.Ldloc_1)
                {
                    drawCallIdx = i - 2;
                    moveNextIdx = i + 1;
                    break;
                }
            }
            if (drawCallIdx < 0)
                throw new Exception($"Could not locate person.Draw in PeopleManager.{mName}");

            var targetDraw = instrs[drawCallIdx];
            var targetSkip = instrs[moveNextIdx];

            // Note: branches before targetDraw jump to targetSkip (MoveNext), so inserting right before targetDraw is safe!
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldloc_1));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldflda, fWorldLoc));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldsflda, fCamPos));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldsflda, fScreenCenter));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldfld, fVecX));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Add));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Ldsfld, fPixelWidth));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Call, isOffscreenXHelper));
            il.InsertBefore(targetDraw, Instruction.Create(OpCodes.Brtrue, targetSkip));
        }

        // 13d. WorldManager.Draw: skip MonsterManager.monstersSortedDrawList.OrderBy().ToList() when Count <= 1
        {
            var wmDraw = wmType.Methods.First(m => m.Name == "Draw" && m.Parameters.Count == 1);
            ExpandShortBranches(wmDraw.Body);
            var instrs = wmDraw.Body.Instructions;
            var il = wmDraw.Body.GetILProcessor();

            var fMonstersList = mmType.Fields.First(f => f.Name == "monstersSortedDrawList");
            var mGit = (GenericInstanceType)fMonstersList.FieldType;
            var mGetCountDef = mGit.Resolve().Methods.First(m => m.Name == "get_Count" && m.Parameters.Count == 0);
            var mGetCount = mod.ImportReference(new MethodReference(mGetCountDef.Name, mGetCountDef.ReturnType, mGit)
            {
                HasThis = true,
                CallingConvention = mGetCountDef.CallingConvention
            });

            int startIdx = -1, endIdx = -1;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldsfld &&
                    instrs[i].Operand is FieldReference fr && fr.Name == "monstersSortedDrawList")
                {
                    bool sawOrder = false, sawToList = false;
                    for (int k = i + 1; k < Math.Min(instrs.Count, i + 18); k++)
                    {
                        if (instrs[k].Operand is MethodReference mr)
                        {
                            if (mr.Name == "OrderBy") sawOrder = true;
                            if (mr.Name == "ToList") sawToList = true;
                        }
                        if (sawOrder && sawToList && instrs[k].OpCode == OpCodes.Stsfld &&
                            instrs[k].Operand is FieldReference sfr && sfr.Name == "monstersSortedDrawList")
                        {
                            startIdx = i;
                            endIdx = k;
                            break;
                        }
                    }
                    if (startIdx >= 0) break;
                }
            }
            if (startIdx < 0 || endIdx < 0)
                throw new Exception("Could not locate monstersSortedDrawList.OrderBy().ToList() in WorldManager.Draw");

            var sortStart = instrs[startIdx];
            var afterSort = instrs[endIdx + 1];
            var guardStart = Instruction.Create(OpCodes.Ldsfld, fMonstersList);
            foreach (var ins in instrs)
            {
                if (ins.Operand == sortStart) ins.Operand = guardStart;
            }
            il.InsertBefore(sortStart, guardStart);
            il.InsertBefore(sortStart, Instruction.Create(OpCodes.Callvirt, mGetCount));
            il.InsertBefore(sortStart, Instruction.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(sortStart, Instruction.Create(OpCodes.Ble, afterSort));
        }
    }

    private static void PatchDrawProfileHook(ModuleDefinition mod, MethodReference beginSample, MethodReference endDrawSample)
    {
        var game1 = mod.GetType("TerrorOfHemasaurus.Game1") ?? throw new Exception("Game1 not found");
        var draw = game1.Methods.First(m => m.Name == "Draw" && m.Parameters.Count == 1);
        ExpandShortBranches(draw.Body);

        var vStart = new VariableDefinition(mod.TypeSystem.Int64);
        draw.Body.Variables.Add(vStart);
        draw.Body.InitLocals = true;

        var il = draw.Body.GetILProcessor();
        var origFirst = draw.Body.Instructions[0];
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Call, beginSample));
        il.InsertBefore(origFirst, Instruction.Create(OpCodes.Stloc, vStart));

        InsertBeforeAllRetsSafe(draw,
            Instruction.Create(OpCodes.Ldloc, vStart),
            Instruction.Create(OpCodes.Call, endDrawSample));
    }
}
