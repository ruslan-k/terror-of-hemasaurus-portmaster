using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;

namespace TohPortHelper
{
    public static class PortConfig
    {
        public static readonly bool OptBloom;
        public static readonly bool OptBloomHalfRes;
        public static readonly bool OptFreeBoot;
        public static readonly bool OptSkipBootFx;
        public static readonly bool OptLazyMusic;
        public static readonly bool OptCullDraw;
        public static readonly bool OptParticles;
        public static readonly bool OptAdaptivePhysics;
        public static readonly bool OptDistortionSkip;
        public static readonly bool OptAudioThrottle;
        public static readonly bool IsLowRam;
        public static readonly bool QaUnlockAll;
        public static readonly string QaAutoStage;
        public static readonly int SystemRamMb;
        public static readonly int MaxElapsedMs;
        public static readonly int PhysicsCcd;
        public static readonly int PhysicsVelIter;
        public static readonly int PhysicsPosIter;
        public static readonly bool ProfileEnabled;

        static PortConfig()
        {
            SystemRamMb = DetectSystemRamMb();
            IsLowRam = SystemRamMb > 0 && SystemRamMb < 1536;
            OptBloom = GetEnvBool("TOH_OPT_BLOOM", true);
            OptBloomHalfRes = GetEnvBool("TOH_OPT_BLOOM_HALFRES", true);
            OptFreeBoot = GetEnvBool("TOH_OPT_FREE_BOOT", true);
            // Auto-skip 176.4 MiB 6800x6800 splash shimmer texture on <=1.5 GB RAM handhelds (e.g. R36S)
            OptSkipBootFx = GetEnvBool("TOH_OPT_SKIP_BOOT_FX", IsLowRam);
            OptLazyMusic = GetEnvBool("TOH_OPT_LAZY_MUSIC", true);
            OptCullDraw = GetEnvBool("TOH_OPT_CULL_DRAW", true);
            OptParticles = GetEnvBool("TOH_OPT_PARTICLES", true);
            OptAdaptivePhysics = GetEnvBool("TOH_OPT_ADAPTIVE_PHYSICS", true);
            OptDistortionSkip = GetEnvBool("TOH_OPT_DISTORTION_SKIP", true);
            OptAudioThrottle = GetEnvBool("TOH_OPT_AUDIO_THROTTLE", true);
            QaUnlockAll = GetEnvBool("TOH_QA_UNLOCK_ALL", false);
            QaAutoStage = Environment.GetEnvironmentVariable("TOH_QA_STAGE") ?? "";
            // On low-RAM/entry-CPU handhelds (R36S), 20ms prevents the 2x-Update VSync cliff (40->15 FPS)
            MaxElapsedMs = GetEnvInt("TOH_MAX_ELAPSED_MS", IsLowRam ? 20 : 34);
            // Zero bodies in Terror of Hemasaurus use IsBullet=true; disabling SolveTOI CCD avoids
            // scanning 5,500+ sleeping building contacts twice per tick (saves 6-45ms/step on heavy stages).
            PhysicsCcd = GetEnvInt("TOH_PHYSICS_CCD", 0);
            PhysicsVelIter = GetEnvInt("TOH_PHYSICS_VEL_ITER", 0);
            PhysicsPosIter = GetEnvInt("TOH_PHYSICS_POS_ITER", 0);
            ProfileEnabled = GetEnvBool("TOH_PROFILE", false);

            Console.WriteLine(
                "[PortMaster] Terror of Hemasaurus ARM64 Helper active: " +
                $"ram={SystemRamMb}MB low_ram={IsLowRam} bloom_mip={OptBloom} bloom_halfres={OptBloomHalfRes} " +
                $"free_boot={OptFreeBoot} skip_boot_fx={OptSkipBootFx} lazy_music={OptLazyMusic} " +
                $"cull_draw={OptCullDraw} opt_particles={OptParticles} adapt_phys={OptAdaptivePhysics} " +
                $"dist_skip={OptDistortionSkip} audio_throt={OptAudioThrottle} max_elapsed_ms={MaxElapsedMs} ccd={PhysicsCcd}" +
                (PhysicsVelIter > 0 ? $" vel_iter={PhysicsVelIter}" : "") +
                (PhysicsPosIter > 0 ? $" pos_iter={PhysicsPosIter}" : "") +
                (ProfileEnabled ? " profile=True" : "") +
                (QaUnlockAll ? " qa_unlock_all=True" : "") +
                (!string.IsNullOrEmpty(QaAutoStage) ? $" qa_stage={QaAutoStage}" : ""));
        }

        private static int GetEnvInt(string name, int defaultVal)
        {
            string val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(val) && int.TryParse(val, out int parsed))
                return parsed;
            return defaultVal;
        }

        private static int DetectSystemRamMb()
        {
            try
            {
                if (System.IO.File.Exists("/proc/meminfo"))
                {
                    foreach (string line in System.IO.File.ReadLines("/proc/meminfo"))
                    {
                        if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        {
                            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                                return (int)(kb / 1024);
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        private static bool GetEnvBool(string name, bool defaultVal)
        {
            string val = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(val))
                return defaultVal;
            return val != "0" && !val.Equals("false", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class PortPatches
    {
        // Cached BloomFilter reflection handles (resolved once)
        private static bool _bloomFieldsResolved;
        private static FieldInfo _fWidth, _fHeight, _fFormat, _fGraphics;
        private static FieldInfo _fMip0, _fMip1, _fMip2, _fMip3, _fMip4, _fMip5;
        private static FieldInfo _fStrengthMult, _fBloomEnabled;
        private static FieldInfo _fDownPasses, _fStr1, _fStr2, _fRad1, _fRad2;
        private static MethodInfo _mDispose;
        private static Texture2D _blackTex1x1;

        // SFX throttle timestamps (0=explosion, 1=scream)
        private static readonly long[] _sfxLastTicks = new long[4];

        // Lightweight Draw profiler accumulators (active only when TOH_PROFILE=1)
        internal static long DrawTicksAccum;
        internal static int DrawFramesAccum;

        // Temporary ContentManager for BootUp logos (200.7 MiB freed upon reaching Menu)
        private static ContentManager _bootContent;
        private static bool _bootUnloaded;

        // Cached game types for ViewManager / BootUp / QA
        private static Assembly _gameAsm;

        private static Assembly GetGameAssembly()
        {
            if (_gameAsm != null) return _gameAsm;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name == "TerrorOfHemasaurus")
                {
                    _gameAsm = a;
                    return _gameAsm;
                }
            }
            return null;
        }

        // ---- AssetManager preloading filter ----
        public static bool ShouldSkipPreload(string assetName)
        {
            if (string.IsNullOrEmpty(assetName)) return false;

            if (PortConfig.OptFreeBoot &&
                (assetName.Equals("Textures\\specialeffect", StringComparison.OrdinalIgnoreCase) ||
                 assetName.Equals("Textures\\gamesbylorenlogo", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("[PortMaster] Deferring boot splash texture: " + assetName);
                return true;
            }

            if (PortConfig.OptLazyMusic &&
                assetName.StartsWith("Music\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        // ---- BootUp temporary ContentManager (frees 200.7 MiB on Menu entry; skips 176.4 MiB FX on low-RAM devices) ----
        private sealed class BootContentManager : ContentManager
        {
            private Texture2D _dummyTex;
            public BootContentManager(IServiceProvider sp, string rootDir) : base(sp, rootDir) { }

            public override T Load<T>(string assetName)
            {
                if (PortConfig.OptSkipBootFx &&
                    typeof(T) == typeof(Texture2D) &&
                    assetName != null &&
                    assetName.Equals("Textures\\specialeffect", StringComparison.OrdinalIgnoreCase))
                {
                    var gds = ServiceProvider.GetService(typeof(IGraphicsDeviceService)) as IGraphicsDeviceService;
                    if (gds?.GraphicsDevice != null)
                    {
                        if (_dummyTex == null || _dummyTex.IsDisposed)
                        {
                            _dummyTex = new Texture2D(gds.GraphicsDevice, 1, 1);
                            _dummyTex.SetData(new[] { Color.Transparent });
                        }
                        Console.WriteLine("[PortMaster] Low-RAM device detected: skipped 176.4 MiB specialeffect.xnb boot shimmer (1x1 transparent)");
                        return (T)(object)_dummyTex;
                    }
                }
                return base.Load<T>(assetName);
            }

            public override void Unload()
            {
                if (_dummyTex != null && !_dummyTex.IsDisposed)
                {
                    _dummyTex.Dispose();
                    _dummyTex = null;
                }
                base.Unload();
            }
        }

        public static ContentManager GetBootContentManager(ContentManager mainContent)
        {
            if (!PortConfig.OptFreeBoot || mainContent == null)
                return mainContent;

            if (_bootContent == null)
            {
                _bootContent = new BootContentManager(mainContent.ServiceProvider, mainContent.RootDirectory);
                _bootUnloaded = false;
                Console.WriteLine("[PortMaster] Loading boot splash textures into temporary ContentManager");
            }
            return _bootContent;
        }

        public static void UnloadBootContent()
        {
            if (!PortConfig.OptFreeBoot || _bootUnloaded)
                return;

            _bootUnloaded = true;
            try
            {
                Assembly asm = GetGameAssembly();
                if (asm != null)
                {
                    Type bootType = asm.GetType("TerrorOfHemasaurus.BootUp");
                    if (bootType != null)
                    {
                        BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                        bootType.GetField("gamesByLorenLogoTex", bf)?.SetValue(null, null);
                        bootType.GetField("specialEffectTex", bf)?.SetValue(null, null);
                        bootType.GetField("GamesByLorenLogo", bf)?.SetValue(null, null);
                        bootType.GetField("SpecialEffectSprite", bf)?.SetValue(null, null);
                        bootType.GetField("DigeratiLogo", bf)?.SetValue(null, null);
                        bootType.GetField("KittehfaceLogo", bf)?.SetValue(null, null);
                    }
                }
                if (_bootContent != null)
                {
                    _bootContent.Unload();
                    _bootContent.Dispose();
                    _bootContent = null;
                }
                GC.Collect();
                Console.WriteLine("[PortMaster] Unloaded 200.7 MiB boot splash textures on Menu entry");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PortMaster] UnloadBootContent warning: " + ex.Message);
            }
        }

        // ---- Handheld Resolution Support ----
        private static bool _handheldModesRegistered;

        public static void RegisterHandheldModes()
        {
            if (_handheldModesRegistered) return;
            try
            {
                Assembly asm = GetGameAssembly();
                if (asm == null) return;
                Type vmType = asm.GetType("TerrorOfHemasaurus.ViewManager");
                Type resType = asm.GetType("TerrorOfHemasaurus.Resolution");
                if (vmType == null || resType == null) return;

                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                IList resList = vmType.GetField("resolutionList", bf)?.GetValue(null) as IList;
                if (resList == null) return;

                FieldInfo fW = resType.GetField("width");
                FieldInfo fH = resType.GetField("height");

                var modes = new (int w, int h, float z, int id)[]
                {
                    (640, 480, 2.0f, 15),
                    (720, 720, 2.25f, 16),
                    (854, 480, 2.0f, 17),
                    (800, 480, 2.0f, 18),
                    (960, 544, 2.0f, 19),
                    (1280, 960, 3.0f, 20),
                    (1080, 1080, 3.0f, 21),
                };

                foreach (var m in modes)
                {
                    bool exists = false;
                    foreach (object r in resList)
                    {
                        if ((int)fW.GetValue(r) == m.w && (int)fH.GetValue(r) == m.h)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        resList.Add(Activator.CreateInstance(resType, m.w, m.h, m.z, m.id));
                    }
                }
                _handheldModesRegistered = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PortMaster] RegisterHandheldModes warning: " + ex.Message);
            }
        }

        public static void EnsureHandheldResolutions(GraphicsDevice graphicsDevice)
        {
            RegisterHandheldModes();
            try
            {
                Assembly asm = GetGameAssembly();
                if (asm == null) return;
                Type vmType = asm.GetType("TerrorOfHemasaurus.ViewManager");
                Type resType = asm.GetType("TerrorOfHemasaurus.Resolution");
                if (vmType == null || resType == null) return;

                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                IList resList = vmType.GetField("resolutionList", bf)?.GetValue(null) as IList;
                IList supList = vmType.GetField("supportedResolutionList", bf)?.GetValue(null) as IList;
                if (resList == null || supList == null) return;

                FieldInfo fW = resType.GetField("width");
                FieldInfo fH = resType.GetField("height");

                DisplayMode cur = graphicsDevice != null
                    ? graphicsDevice.Adapter.CurrentDisplayMode
                    : GraphicsAdapter.DefaultAdapter.CurrentDisplayMode;

                int cw = cur.Width;
                int ch = cur.Height;

                object existingRes = null;
                foreach (object r in resList)
                {
                    if ((int)fW.GetValue(r) == cw && (int)fH.GetValue(r) == ch)
                    {
                        existingRes = r;
                        break;
                    }
                }

                if (existingRes == null)
                {
                    float zoom = ComputeHandheldZoom(cw, ch);
                    existingRes = Activator.CreateInstance(resType, cw, ch, zoom, 99);
                    resList.Add(existingRes);
                    Console.WriteLine($"[PortMaster] Registered dynamic handheld resolution {cw}x{ch} (zoom={zoom:F2})");
                }

                bool inSup = false;
                foreach (object r in supList)
                {
                    if ((int)fW.GetValue(r) == cw && (int)fH.GetValue(r) == ch)
                    {
                        inSup = true;
                        break;
                    }
                }

                if (!inSup && existingRes != null)
                {
                    supList.Insert(0, existingRes);
                    Console.WriteLine($"[PortMaster] Added native {cw}x{ch} to supportedResolutionList");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PortMaster] EnsureHandheldResolutions warning: " + ex.Message);
            }
        }

        private static float ComputeHandheldZoom(int w, int h)
        {
            if (w == 640 && h == 480) return 2.0f;
            if (w == 720 && h == 720) return 2.25f;
            if (w == 854 && h == 480) return 2.0f;
            if (w == 800 && h == 480) return 2.0f;
            if (w == 960 && h == 544) return 2.0f;
            if (w == 1280 && h == 960) return 3.0f;
            if (w == 1080 && h == 1080) return 3.0f;
            float z = (float)Math.Round(h / 240.0);
            if (z < 1.5f) z = 1.5f;
            return z;
        }

        // ---- BloomFilter Mip Pyramid + Zero-Strength Skip ----
        private static void ResolveBloomFields(Type bloomType)
        {
            if (_bloomFieldsResolved) return;
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _fWidth = bloomType.GetField("_width", bf);
            _fHeight = bloomType.GetField("_height", bf);
            _fFormat = bloomType.GetField("_renderTargetFormat", bf);
            _fGraphics = bloomType.GetField("_graphicsDevice", bf);
            _fMip0 = bloomType.GetField("_bloomRenderTarget2DMip0", bf);
            _fMip1 = bloomType.GetField("_bloomRenderTarget2DMip1", bf);
            _fMip2 = bloomType.GetField("_bloomRenderTarget2DMip2", bf);
            _fMip3 = bloomType.GetField("_bloomRenderTarget2DMip3", bf);
            _fMip4 = bloomType.GetField("_bloomRenderTarget2DMip4", bf);
            _fMip5 = bloomType.GetField("_bloomRenderTarget2DMip5", bf);
            _fStrengthMult = bloomType.GetField("BloomStrengthMultiplier", bf);
            _fDownPasses = bloomType.GetField("BloomDownsamplePasses", bf);
            _fStr1 = bloomType.GetField("_bloomStrength1", bf);
            _fStr2 = bloomType.GetField("_bloomStrength2", bf);
            _fRad1 = bloomType.GetField("_bloomRadius1", bf);
            _fRad2 = bloomType.GetField("_bloomRadius2", bf);
            _mDispose = bloomType.GetMethod("Dispose", bf);
            Assembly asm = GetGameAssembly();
            if (asm != null)
            {
                _fBloomEnabled = asm.GetType("TerrorOfHemasaurus.EffectManager")
                    ?.GetField("BloomEnabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            _bloomFieldsResolved = true;
        }

        public static Texture2D TrySkipBloomDraw(object bloomFilter, ref int width, ref int height)
        {
            if (!PortConfig.OptBloom)
                return null;

            ResolveBloomFields(bloomFilter.GetType());
            bool bloomOn = _fBloomEnabled == null || (bool)_fBloomEnabled.GetValue(null);
            float mult = (float)_fStrengthMult.GetValue(bloomFilter);
            if (!bloomOn || mult <= 0.001f)
            {
                GraphicsDevice gd = (GraphicsDevice)_fGraphics.GetValue(bloomFilter);
                if (gd != null)
                {
                    if (_blackTex1x1 == null || _blackTex1x1.IsDisposed)
                    {
                        _blackTex1x1 = new Texture2D(gd, 1, 1);
                        _blackTex1x1.SetData(new[] { Color.Transparent });
                    }
                    return _blackTex1x1;
                }
            }

            if (PortConfig.OptBloomHalfRes && (width >= 1280 || PortConfig.IsLowRam))
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }

            // On low-RAM R36S (640x480), use the game's own 2-downsample Cheap preset
            // (320x240 -> 160x120 -> 80x60: 5 FBO passes instead of 11, saving 6 FBO switches/frame).
            if (PortConfig.IsLowRam && PortConfig.OptBloomHalfRes && _fDownPasses != null)
            {
                int curW = (int)_fWidth.GetValue(bloomFilter);
                int curH = (int)_fHeight.GetValue(bloomFilter);
                if (curW == width && curH == height && (int)_fDownPasses.GetValue(bloomFilter) > 2)
                {
                    _fDownPasses.SetValue(bloomFilter, 2);
                    _fStr1?.SetValue(bloomFilter, 0.8f);
                    _fStr2?.SetValue(bloomFilter, 2.0f);
                    _fRad1?.SetValue(bloomFilter, 2.0f);
                    _fRad2?.SetValue(bloomFilter, 2.0f);
                    Console.WriteLine("[PortMaster] Low-RAM Bloom tuned to 2-downsample Cheap pyramid (5 FBO passes vs 11)");
                }
            }

            return null;
        }

        public static bool UpdateBloomTargets(object bloomFilter, int width, int height)
        {
            if (!PortConfig.OptBloom)
                return false;

            ResolveBloomFields(bloomFilter.GetType());
            GraphicsDevice gd = (GraphicsDevice)_fGraphics.GetValue(bloomFilter);
            if (gd == null) return false;

            SurfaceFormat fmt = (SurfaceFormat)_fFormat.GetValue(bloomFilter);
            if (fmt == 0 && Enum.IsDefined(typeof(SurfaceFormat), SurfaceFormat.Color))
            {
                // Note: SurfaceFormat.Color == 0, which is valid RGBA8
            }

            _fWidth.SetValue(bloomFilter, width);
            _fHeight.SetValue(bloomFilter, height);

            if (_fMip0.GetValue(bloomFilter) != null)
            {
                _mDispose.Invoke(bloomFilter, null);
            }

            int w0 = Math.Max(1, width);  int h0 = Math.Max(1, height);
            int w1 = Math.Max(1, w0 / 2); int h1 = Math.Max(1, h0 / 2);
            int w2 = Math.Max(1, w1 / 2); int h2 = Math.Max(1, h1 / 2);
            bool cheapMips = PortConfig.IsLowRam && PortConfig.OptBloomHalfRes;
            int w3 = cheapMips ? 1 : Math.Max(1, w2 / 2); int h3 = cheapMips ? 1 : Math.Max(1, h2 / 2);
            int w4 = cheapMips ? 1 : Math.Max(1, w3 / 2); int h4 = cheapMips ? 1 : Math.Max(1, h3 / 2);
            int w5 = cheapMips ? 1 : Math.Max(1, w4 / 2); int h5 = cheapMips ? 1 : Math.Max(1, h4 / 2);

            _fMip0.SetValue(bloomFilter, new RenderTarget2D(gd, w0, h0, false, fmt, DepthFormat.None, 0, RenderTargetUsage.DiscardContents));
            _fMip1.SetValue(bloomFilter, new RenderTarget2D(gd, w1, h1, false, fmt, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));
            _fMip2.SetValue(bloomFilter, new RenderTarget2D(gd, w2, h2, false, fmt, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));
            _fMip3.SetValue(bloomFilter, new RenderTarget2D(gd, w3, h3, false, fmt, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));
            _fMip4.SetValue(bloomFilter, new RenderTarget2D(gd, w4, h4, false, fmt, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));
            _fMip5.SetValue(bloomFilter, new RenderTarget2D(gd, w5, h5, false, fmt, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));

            Console.WriteLine($"[PortMaster] Bloom mip pyramid allocated: {w0}x{h0} -> {w1}x{h1} -> {w2}x{h2} -> {w3}x{h3} -> {w4}x{h4} -> {w5}x{h5}");
            return true;
        }

        // ---- Off-screen Building & Ambient Draw Culling (zero visual loss) ----
        public static bool IsBuildingOffscreen(float xPos, int blockWidth, float camCenterX, int pixelWidth)
        {
            if (!PortConfig.OptCullDraw) return false;
            float halfView = (pixelWidth > 0 ? pixelWidth : 640) * 0.5f + 420f;
            float bLeft = xPos - 64f;
            float bRight = xPos + blockWidth * 16f + 64f;
            return bRight < camCenterX - halfView || bLeft > camCenterX + halfView;
        }

        public static bool IsPointOffscreenX(float x, float camCenterX, int pixelWidth)
        {
            if (!PortConfig.OptCullDraw) return false;
            float halfView = (pixelWidth > 0 ? pixelWidth : 640) * 0.5f + 320f;
            return x < camCenterX - halfView || x > camCenterX + halfView;
        }

        // ---- SFX flood throttle (prevents InstancePlayLimitException storms during tall collapses) ----
        public static bool CanPlaySfx(int bucket, int minIntervalMs)
        {
            if (!PortConfig.OptAudioThrottle) return true;
            if ((uint)bucket >= (uint)_sfxLastTicks.Length) return true;
            long now = Stopwatch.GetTimestamp();
            long minTicks = (long)(Stopwatch.Frequency * (minIntervalMs / 1000.0));
            if (now - _sfxLastTicks[bucket] < minTicks)
                return false;
            _sfxLastTicks[bucket] = now;
            return true;
        }

        // ---- Optional Draw timing hook (no-op unless TOH_PROFILE=1) ----
        public static long BeginProfileSample()
        {
            return PortConfig.ProfileEnabled ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void EndDrawSample(long startTicks)
        {
            if (startTicks != 0L)
            {
                DrawTicksAccum += Stopwatch.GetTimestamp() - startTicks;
                DrawFramesAccum++;
            }
        }

        // ---- QA Stage Unlock Hook (OFF unless TOH_QA_UNLOCK_ALL=1) ----
        public static bool ShouldQaUnlockAll()
        {
            return PortConfig.QaUnlockAll;
        }
    }
}
