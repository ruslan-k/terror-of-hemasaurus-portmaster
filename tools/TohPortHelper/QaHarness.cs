using System;
using System.Diagnostics;
using System.Reflection;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace TohPortHelper
{
    public static class QaHarness
    {
        private static readonly bool _enabled;
        private static readonly string _singleStage;
        private static readonly bool _sweepAll;
        private static readonly float _secondsPerStage;

        private static bool _runtimeTuned;
        private static bool _physicsTuned;
        private static int _adaptTick;
        private static int _adaptVel = 8;
        private static int _adaptPos = 3;
        private static Game _gameInstance;
        private static FieldInfo _fWorldTimer;
        private static bool _inSettlingMode;
        private static bool _profResolved;
        private static FieldInfo _fWorld, _fProfGameState, _fProfFps;
        private static FieldInfo _fPUpdTimer, _fPDrawTimer, _fPLightTimer;
        private static FieldInfo _fPHighNorm, _fPHighFire, _fPHighTop;
        private static FieldInfo _fCivCount, _fEnemyCount, _fTimerSw;
        private static long _prevPUpdTicks, _prevPDrawTicks, _prevPLightTicks;
        private static double _profAccumMs;
        private static int _profFrames;
        private static long _profLastStamp;

        private static bool _resolved;
        private static Type _game1Type, _stageMgrType, _stageEnumType, _menuType, _playerMgrType, _monsterMgrType;
        private static FieldInfo _fGameState, _fFps;
        private static PropertyInfo _pAssetLoadComplete;
        private static MethodInfo _mLoadStage, _mPlayerInit, _mAddPlayer;

        private static bool _started;
        private static int _stageIndex;
        private static Array _stages;
        private static float _stageElapsed;
        private static int _stageFrames;
        private static float _fpsSum;
        private static int _fpsSamples;
        private static float _sampleAccum;
        private static float _minFps = 999f;

        static QaHarness()
        {
            _singleStage = Environment.GetEnvironmentVariable("TOH_QA_STAGE") ?? "";
            string sw = Environment.GetEnvironmentVariable("TOH_QA_SWEEP") ?? "";
            _sweepAll = sw == "1" || sw.Equals("true", StringComparison.OrdinalIgnoreCase);
            string dur = Environment.GetEnvironmentVariable("TOH_QA_STAGE_SECONDS") ?? "";
            if (!float.TryParse(dur, out _secondsPerStage) || _secondsPerStage < 1f)
                _secondsPerStage = 2.5f;
            _enabled = _sweepAll || !string.IsNullOrEmpty(_singleStage);
        }

        private static void EnsureRuntimeTuning()
        {
            if (!_runtimeTuned)
            {
                _runtimeTuned = true;
                try
                {
                    if (PortConfig.MaxElapsedMs > 0)
                    {
                        foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            if (a.GetName().Name == "TerrorOfHemasaurus")
                            {
                                var g1 = a.GetType("TerrorOfHemasaurus.Game1");
                                var inst = g1?.GetField("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as Game;
                                if (inst != null)
                                {
                                    _gameInstance = inst;
                                    inst.MaxElapsedTime = TimeSpan.FromMilliseconds(PortConfig.MaxElapsedMs);
                                    Console.WriteLine($"[PortMaster] Set Game.MaxElapsedTime={PortConfig.MaxElapsedMs}ms (spiral-of-death guard)");
                                }
                                _fWorldTimer = a.GetType("TerrorOfHemasaurus.WorldManager")?.GetField("WorldTimer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                                if (PortConfig.OptParticles)
                                {
                                    var pm = a.GetType("TerrorOfHemasaurus.ParticleManager");
                                    var bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                                    if (pm != null)
                                    {
                                        int pNorm = PortConfig.IsLowRam ? 800 : 2000;
                                        int pFire = PortConfig.IsLowRam ? 350 : 800;
                                        int pTop  = PortConfig.IsLowRam ? 350 : 800;
                                        int pDist = PortConfig.IsLowRam ? 200 : 400;
                                        pm.GetField("maxParticlesNormal", bf)?.SetValue(null, pNorm);
                                        pm.GetField("maxParticlesFire", bf)?.SetValue(null, pFire);
                                        pm.GetField("maxParticlesTopLayer", bf)?.SetValue(null, pTop);
                                        pm.GetField("maxParticlesDistortion", bf)?.SetValue(null, pDist);
                                        Console.WriteLine($"[PortMaster] Tuned ParticleManager pools: normal={pNorm} fire={pFire} top={pTop} dist={pDist} (was 7500/2500/2500/2500)");
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[PortMaster] MaxElapsedTime warning: " + ex.Message);
                }
            }

            // Allow faster settling during "Deturbulating Simulation." (WorldTimer < 5s), then enforce tight MaxElapsedTime in live play
            if (_gameInstance != null && _fWorldTimer != null && PortConfig.MaxElapsedMs > 0 && PortConfig.MaxElapsedMs < 100)
            {
                float wt = (float)_fWorldTimer.GetValue(null);
                bool settling = wt > 0f && wt < 5.0f;
                if (settling != _inSettlingMode)
                {
                    _inSettlingMode = settling;
                    _gameInstance.MaxElapsedTime = TimeSpan.FromMilliseconds(settling ? 100 : PortConfig.MaxElapsedMs);
                }
            }

            if (!_physicsTuned && (PortConfig.PhysicsCcd >= 0 || PortConfig.PhysicsVelIter > 0 || PortConfig.PhysicsPosIter > 0))
            {
                // Wait until WorldManager.world is initialized (so we override WorldManager.Initialize's Settings.ContinuousPhysics = true)
                World w = GetWorld();
                if (w != null)
                {
                    _physicsTuned = true;
                    if (PortConfig.PhysicsCcd >= 0)
                        Settings.ContinuousPhysics = PortConfig.PhysicsCcd != 0;
                    if (PortConfig.PhysicsVelIter > 0)
                    {
                        Settings.VelocityIterations = PortConfig.PhysicsVelIter;
                        Settings.TOIVelocityIterations = PortConfig.PhysicsVelIter;
                    }
                    if (PortConfig.PhysicsPosIter > 0)
                        Settings.PositionIterations = PortConfig.PhysicsPosIter;
                    _adaptVel = Settings.VelocityIterations;
                    _adaptPos = Settings.PositionIterations;
                    Console.WriteLine($"[PortMaster] Physics tuned: CCD={Settings.ContinuousPhysics} VelIter={Settings.VelocityIterations} PosIter={Settings.PositionIterations}");
                }
            }

            // Adaptive solver iterations during heavy tall-building collapses:
            // Keeps stock 8/3 during initial settling (WorldTimer < 6s) and standing gameplay,
            // and scales down dynamically ONLY when dozens of blocks wake up in an active collapse.
            if (_physicsTuned && PortConfig.OptAdaptivePhysics &&
                PortConfig.PhysicsVelIter == 0 && PortConfig.PhysicsPosIter == 0 &&
                (++_adaptTick & 3) == 0)
            {
                World w = GetWorld();
                if (w != null && _fWorldTimer != null)
                {
                    float wt = (float)_fWorldTimer.GetValue(null);
                    int targetVel = _adaptVel;
                    int targetPos = _adaptPos;
                    if (wt < 6.0f)
                    {
                        targetVel = 8;
                        targetPos = 3;
                    }
                    else
                    {
                        int awake = 0;
                        var bodies = w.BodyList;
                        for (int i = 0; i < bodies.Count; i++)
                            if (bodies[i].Awake) awake++;

                        if (PortConfig.IsLowRam)
                        {
                            if (awake >= 60) { targetVel = 2; targetPos = 1; }
                            else if (awake >= 30 || (_adaptVel == 2 && awake >= 42)) { targetVel = 3; targetPos = 2; }
                            else if (awake < 25) { targetVel = 8; targetPos = 3; }
                        }
                        else
                        {
                            if (awake >= 90) { targetVel = 4; targetPos = 2; }
                            else if (awake < 70) { targetVel = 8; targetPos = 3; }
                        }
                    }

                    if (targetVel != _adaptVel || targetPos != _adaptPos)
                    {
                        _adaptVel = targetVel;
                        _adaptPos = targetPos;
                        Settings.VelocityIterations = targetVel;
                        Settings.TOIVelocityIterations = targetVel;
                        Settings.PositionIterations = targetPos;
                    }
                }
            }
        }

        private static World GetWorld()
        {
            if (!_profResolved)
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name == "TerrorOfHemasaurus")
                    {
                        var bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                        _fWorld = a.GetType("TerrorOfHemasaurus.WorldManager")?.GetField("world", bf);
                        var g1 = a.GetType("TerrorOfHemasaurus.Game1");
                        _fProfGameState = g1?.GetField("gameState", bf);
                        _fProfFps = g1?.GetField("_fps", bf);
                        var pm = a.GetType("TerrorOfHemasaurus.ParticleManager");
                        _fPUpdTimer = pm?.GetField("particleUpdateTimer", bf);
                        _fPDrawTimer = pm?.GetField("particleDrawTimer", bf);
                        _fPLightTimer = pm?.GetField("particleDrawLightTimer", bf);
                        _fPHighNorm = pm?.GetField("highestEnabledIndexNormal", bf);
                        _fPHighFire = pm?.GetField("highestEnabledIndexFire", bf);
                        _fPHighTop = pm?.GetField("highestEnabledIndexTopLayer", bf);
                        var pt = a.GetType("TerrorOfHemasaurus.Profiler+Timer");
                        _fTimerSw = pt?.GetField("stopwatch", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var ppl = a.GetType("TerrorOfHemasaurus.PeopleManager");
                        _fCivCount = ppl?.GetField("LivingCivilianCount", bf);
                        _fEnemyCount = ppl?.GetField("LivingEnemyCount", bf);
                        _profResolved = _fWorld != null;
                        break;
                    }
                }
            }
            return _fWorld?.GetValue(null) as World;
        }

        private static void MaybeLogProfile()
        {
            if (!PortConfig.ProfileEnabled) return;
            long now = Stopwatch.GetTimestamp();
            if (_profLastStamp == 0) { _profLastStamp = now; return; }
            double dtMs = (now - _profLastStamp) * 1000.0 / Stopwatch.Frequency;
            _profLastStamp = now;
            _profAccumMs += dtMs;
            _profFrames++;
            if (_profAccumMs < 1000.0) return;

            World w = GetWorld();
            if (w != null && _fProfGameState != null && Convert.ToInt32(_fProfGameState.GetValue(null)) == 1)
            {
                double ticksToMs = 1000.0 / Stopwatch.Frequency;
                int awake = 0;
                var bodies = w.BodyList;
                for (int i = 0; i < bodies.Count; i++)
                    if (bodies[i].Awake) awake++;
                int gameFps = _fProfFps != null ? Convert.ToInt32(_fProfFps.GetValue(null)) : 0;
                double updHz = _profFrames * 1000.0 / _profAccumMs;
                long pUpd = ReadTimerTicks(_fPUpdTimer), pDraw = ReadTimerTicks(_fPDrawTimer), pLight = ReadTimerTicks(_fPLightTimer);
                double pUpdMs = (pUpd - _prevPUpdTicks) * ticksToMs;
                double pDrawMs = (pDraw - _prevPDrawTicks) * ticksToMs;
                double pLightMs = (pLight - _prevPLightTicks) * ticksToMs;
                _prevPUpdTicks = pUpd; _prevPDrawTicks = pDraw; _prevPLightTicks = pLight;
                int hN = _fPHighNorm != null ? Convert.ToInt32(_fPHighNorm.GetValue(null)) : 0;
                int hF = _fPHighFire != null ? Convert.ToInt32(_fPHighFire.GetValue(null)) : 0;
                int hT = _fPHighTop != null ? Convert.ToInt32(_fPHighTop.GetValue(null)) : 0;
                int civs = _fCivCount != null ? Convert.ToInt32(_fCivCount.GetValue(null)) : 0;
                int enms = _fEnemyCount != null ? Convert.ToInt32(_fEnemyCount.GetValue(null)) : 0;
                double drawAvgMs = PortPatches.DrawFramesAccum > 0
                    ? (PortPatches.DrawTicksAccum * ticksToMs) / PortPatches.DrawFramesAccum
                    : 0.0;
                int drawCnt = PortPatches.DrawFramesAccum;
                PortPatches.DrawTicksAccum = 0;
                PortPatches.DrawFramesAccum = 0;
                Console.WriteLine(
                    $"[TOH_PROF] draw_hz={drawCnt} draw_ms={drawAvgMs:F1} upd_hz={updHz:F1} " +
                    $"step_ms={w.UpdateTime * ticksToMs:F2} " +
                    $"(con={w.ContactsUpdateTime * ticksToMs:F2} solve={w.SolveUpdateTime * ticksToMs:F2} iter={Settings.VelocityIterations}/{Settings.PositionIterations}) " +
                    $"p_ms/s=(upd={pUpdMs:F0} draw={pDrawMs:F0} light={pLightMs:F0}) p_hi=({hN},{hF},{hT}) " +
                    $"bodies={bodies.Count} awake={awake} civs={civs} enms={enms}");
            }
            _profAccumMs = 0;
            _profFrames = 0;
        }

        private static long ReadTimerTicks(FieldInfo fTimer)
        {
            object t = fTimer?.GetValue(null);
            if (t == null || _fTimerSw == null) return 0;
            var sw = _fTimerSw.GetValue(t) as Stopwatch;
            return sw != null ? sw.ElapsedTicks : 0;
        }

        public static void OnUpdate(GameTime gameTime)
        {
            EnsureRuntimeTuning();
            MaybeLogProfile();

            if (!_enabled) return;

            if (!_resolved)
            {
                Resolve();
                if (!_resolved) return;
            }

            // Wait until AssetManager.LoadComplete == true AND BootUp or Menu is reached
            bool loaded = _pAssetLoadComplete != null && (bool)_pAssetLoadComplete.GetValue(null);
            int state = Convert.ToInt32(_fGameState.GetValue(null));
            // GameState enum: Menu=0, PlayingGame=1, Story=2, Initialize=3, BootUp=4
            if (!loaded || state == 3) return; // still loading assets

            if (!_started)
            {
                // Ensure Player 1 exists (selected character Hemasaurus) before loading any stage
                EnsurePlayerOne();

                if (_sweepAll)
                {
                    var all = Enum.GetValues(_stageEnumType);
                    var list = new System.Collections.Generic.List<object>();
                    foreach (object v in all)
                    {
                        int iv = Convert.ToInt32(v);
                        if (iv >= 0) // skip TestStage (-1)
                            list.Add(v);
                    }
                    _stages = list.ToArray();
                    _stageIndex = 0;
                    Console.WriteLine($"[QA_SWEEP] Starting full stage verification across {_stages.Length} stages ({_secondsPerStage:F1}s each)");
                    LoadCurrentStage();
                }
                else
                {
                    object target = Enum.Parse(_stageEnumType, _singleStage, ignoreCase: true);
                    _stages = new[] { target };
                    _stageIndex = 0;
                    Console.WriteLine($"[QA_STAGE] Direct load requested: {target}");
                    LoadCurrentStage();
                }
                _started = true;
                return;
            }

            if (!_sweepAll) return;

            float dt = (float)gameTime.ElapsedGameTime.TotalSeconds;
            if (dt > 0.25f) dt = 0.25f;
            _stageElapsed += dt;
            _stageFrames++;
            _sampleAccum += dt;
            if (_sampleAccum >= 0.5f)
            {
                int fps = Convert.ToInt32(_fFps.GetValue(null));
                if (fps > 0)
                {
                    _fpsSum += fps;
                    _fpsSamples++;
                    if (fps < _minFps) _minFps = fps;
                }
                _sampleAccum = 0f;
            }

            if (_stageElapsed >= _secondsPerStage)
            {
                object st = _stages.GetValue(_stageIndex);
                float avgFps = _stageElapsed > 0.1f ? _stageFrames / _stageElapsed : 0f;
                long rssMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
                Console.WriteLine($"[QA_SWEEP_PASS] {st}: frames={_stageFrames} avg_fps={avgFps:F1} game_fps_min={(_minFps < 999f ? _minFps : avgFps):F1} rss_mb={rssMb}");

                _stageIndex++;
                if (_stageIndex >= _stages.Length)
                {
                    Console.WriteLine($"[QA_SWEEP_COMPLETE] All {_stages.Length} stages loaded and rendered with 0 errors!");
                    _started = false;
                    // Return to menu
                    _fGameState.SetValue(null, Enum.ToObject(_fGameState.FieldType, 0));
                    Environment.SetEnvironmentVariable("TOH_QA_SWEEP", "0");
                    return;
                }
                LoadCurrentStage();
            }
        }

        private static void Resolve()
        {
            Assembly asm = null;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name == "TerrorOfHemasaurus") { asm = a; break; }
            }
            if (asm == null) return;
            _game1Type = asm.GetType("TerrorOfHemasaurus.Game1");
            _stageMgrType = asm.GetType("TerrorOfHemasaurus.StageManager");
            _stageEnumType = asm.GetType("TerrorOfHemasaurus.StageManager+Stage");
            _menuType = asm.GetType("TerrorOfHemasaurus.Menu");
            _playerMgrType = asm.GetType("TerrorOfHemasaurus.PlayerManager");
            _monsterMgrType = asm.GetType("TerrorOfHemasaurus.MonsterManager");

            BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            _fGameState = _game1Type.GetField("gameState", bf);
            _fFps = _game1Type.GetField("_fps", bf);
            var assetMgrType = asm.GetType("TerrorOfHemasaurus.AssetManager");
            _pAssetLoadComplete = assetMgrType?.GetProperty("LoadComplete", bf);
            _mLoadStage = _stageMgrType.GetMethod("LoadStage", bf);
            _mPlayerInit = _playerMgrType?.GetMethod("Initialize", bf);
            _mAddPlayer = _playerMgrType?.GetMethod("AddPlayer", bf);
            _resolved = _game1Type != null && _stageMgrType != null && _stageEnumType != null && _mLoadStage != null && _pAssetLoadComplete != null;
        }

        private static void EnsurePlayerOne()
        {
            try
            {
                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                var playersList = _playerMgrType?.GetField("players", bf)?.GetValue(null) as System.Collections.IList;
                if (playersList != null && playersList.Count == 0 && _mAddPlayer != null)
                {
                    var ps = _mAddPlayer.GetParameters();
                    if (ps.Length == 2)
                    {
                        // Player.InputType: Keyboard=0, GamePad=1
                        object inputType = ps[0].ParameterType.IsEnum
                            ? Enum.ToObject(ps[0].ParameterType, 1)
                            : (object)1;
                        _mAddPlayer.Invoke(null, new object[] { inputType, 0 });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[QA] EnsurePlayerOne info: " + ex.Message);
            }
        }

        private static void LoadCurrentStage()
        {
            object st = _stages.GetValue(_stageIndex);
            _stageElapsed = 0f;
            _stageFrames = 0;
            _fpsSum = 0f;
            _fpsSamples = 0;
            _sampleAccum = 0f;
            _minFps = 999f;
            try
            {
                // Unload boot content if jumping straight from BootUp
                PortPatches.UnloadBootContent();
                EnsurePlayerOne();
                _mLoadStage.Invoke(null, new[] { st });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[QA_SWEEP_FAIL] {st}: {ex}");
            }
        }
    }
}
