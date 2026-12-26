using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Content;

namespace TohPortHelper
{
    public static class LazyMusic
    {
        private sealed class TrackSpec
        {
            public readonly string FieldName;
            public readonly string AssetName;
            public readonly float BaseVolume;
            public readonly bool IsLooped;
            public readonly int TrackEnumValue;
            public SoundEffectInstance Token;

            public TrackSpec(string fieldName, string assetName, float baseVolume, bool isLooped, int trackEnumValue)
            {
                FieldName = fieldName;
                AssetName = assetName;
                BaseVolume = baseVolume;
                IsLooped = isLooped;
                TrackEnumValue = trackEnumValue;
            }
        }

        private static readonly TrackSpec[] Specs = new[]
        {
            new TrackSpec("track1",          "Music\\1",             0.50f, true,  0),
            new TrackSpec("menuTrack",       "Music\\menu",          0.50f, true,  1),
            new TrackSpec("bonusTrack",      "Music\\bonus",         0.50f, true,  2),
            new TrackSpec("storyTrack",      "Music\\story",         0.40f, true,  3),
            new TrackSpec("stageclearTrack", "Music\\stageclear",    0.60f, false, 4),
            new TrackSpec("track2",          "Music\\2",             0.50f, true,  5),
            new TrackSpec("track3",          "Music\\3",             0.50f, true,  6),
            new TrackSpec("newsTrack",       "Music\\news",          0.50f, true,  7),
            new TrackSpec("gameOverTrack",   "Music\\gameover",      0.50f, false, 8),
            new TrackSpec("betrayed",        "Music\\betrayed",      0.50f, true,  9),
            new TrackSpec("boss",            "Music\\boss",          0.43f, true,  10),
            new TrackSpec("fire",            "Music\\fire",          0.50f, true,  11),
            new TrackSpec("goofy",           "Music\\goofy",         0.40f, true,  12),
            new TrackSpec("nighttime",       "Music\\nighttime",     0.50f, true,  13),
            new TrackSpec("timetravel",      "Music\\timetravel",    0.50f, true,  14),
            new TrackSpec("horrorTrack",     "Music\\horror",        0.50f, true,  15),
            new TrackSpec("jokeTrack",       "Music\\joke",          0.35f, true,  16),
            new TrackSpec("track4",          "Music\\4",             0.50f, true,  17),
            new TrackSpec("track5",          "Music\\5",             0.50f, true,  18),
            new TrackSpec("betrayedshort",   "Music\\betrayedshort", 0.50f, true,  19),
            new TrackSpec("nightmareTrack",  "Music\\nightmare",     0.55f, true,  20),
            new TrackSpec("suiteTrack",      "Music\\suite",         0.50f, false, 21),
        };

        private static readonly Dictionary<SoundEffectInstance, TrackSpec> TokenToSpec = new Dictionary<SoundEffectInstance, TrackSpec>();
        private static readonly Dictionary<string, TrackSpec> NameToSpec = new Dictionary<string, TrackSpec>();

        private static SoundEffect _dummySfx;
        private static ContentManager _musicContent;
        private static TrackSpec _loadedSpec;
        private static SoundEffectInstance _activeRealInstance;
        private static bool _active;

        // Cached MusicManager fields
        private static Type _mmType;
        private static FieldInfo _fCurrentTrack, _fOnDeck, _fCurrentTrackName;
        private static FieldInfo _fMusicVolume, _fMusicEnabled, _fFader;
        private static FieldInfo _fTransitioning, _fFadingOut, _fFadingIn, _fFadingToNothing;
        private static FieldInfo _fElapsed, _fInitialized, _fRandomPool;
        private static FieldInfo _fTimeScale;

        public static bool IsActive => PortConfig.OptLazyMusic;

        public static bool Initialize()
        {
            if (!PortConfig.OptLazyMusic)
                return false;

            if (_active)
                return true;

            try
            {
                Assembly gameAsm = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name == "TerrorOfHemasaurus")
                    {
                        gameAsm = a;
                        break;
                    }
                }
                if (gameAsm == null) return false;

                Type game1Type = gameAsm.GetType("TerrorOfHemasaurus.Game1");
                _mmType = gameAsm.GetType("TerrorOfHemasaurus.MusicManager");
                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Game gameInstance = (Game)game1Type.GetField("instance", bf).GetValue(null);
                _fTimeScale = game1Type.GetField("timeScale", bf);

                _musicContent = new ContentManager(gameInstance.Services, gameInstance.Content.RootDirectory);

                _fCurrentTrack = _mmType.GetField("currentTrack", bf);
                _fOnDeck = _mmType.GetField("onDeck", bf);
                _fCurrentTrackName = _mmType.GetField("currentTrackName", bf);
                _fMusicVolume = _mmType.GetField("MusicVolume", bf);
                _fMusicEnabled = _mmType.GetField("MusicEnabled", bf);
                _fFader = _mmType.GetField("fader", bf);
                _fTransitioning = _mmType.GetField("transitioningToNewTrack", bf);
                _fFadingOut = _mmType.GetField("fadingOut", bf);
                _fFadingIn = _mmType.GetField("fadingIn", bf);
                _fFadingToNothing = _mmType.GetField("fadingToNothing", bf);
                _fElapsed = _mmType.GetField("elapsed", bf);
                _fInitialized = _mmType.GetField("initialized", bf);
                _fRandomPool = _mmType.GetField("randomTrackPool", bf);

                // Create tiny 4-byte PCM dummy sound to generate lightweight distinct SoundEffectInstance tokens
                _dummySfx = new SoundEffect(new byte[4], 44100, AudioChannels.Stereo);

                TokenToSpec.Clear();
                NameToSpec.Clear();

                foreach (TrackSpec spec in Specs)
                {
                    SoundEffectInstance tok = _dummySfx.CreateInstance();
                    tok.IsLooped = spec.IsLooped;
                    tok.Volume = 0f;
                    spec.Token = tok;
                    TokenToSpec[tok] = spec;
                    NameToSpec[spec.FieldName] = spec;
                    _mmType.GetField(spec.FieldName, bf)?.SetValue(null, tok);
                }

                List<SoundEffectInstance> pool = (List<SoundEffectInstance>)_fRandomPool.GetValue(null);
                pool.Clear();
                string[] poolNames = { "betrayed", "boss", "fire", "goofy", "nighttime", "track1", "track2", "track3", "track4", "track5" };
                foreach (string n in poolNames)
                    pool.Add(NameToSpec[n].Token);

                _fOnDeck.SetValue(null, NameToSpec["track1"].Token);
                _fCurrentTrack.SetValue(null, NameToSpec["menuTrack"].Token);
                _fFadingToNothing.SetValue(null, false);
                _fInitialized.SetValue(null, true);
                _active = true;

                Console.WriteLine("[PortMaster] LazyMusic initialized (22 tracks deferred, ~405 MiB RAM saved)");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PortMaster] LazyMusic.Initialize FAILED: " + ex);
                return false;
            }
        }

        private static float GetMusicVolume() => (float)_fMusicVolume.GetValue(null);
        private static bool GetMusicEnabled() => (bool)_fMusicEnabled.GetValue(null);
        private static float GetFader() => (float)_fFader.GetValue(null);
        private static void SetFader(float v) => _fFader.SetValue(null, v);

        private static void StopReal()
        {
            if (_activeRealInstance != null)
            {
                try
                {
                    if (!_activeRealInstance.IsDisposed && _activeRealInstance.State != SoundState.Stopped)
                        _activeRealInstance.Stop();
                }
                catch { }
            }
        }

        private static void PlaySpec(TrackSpec spec)
        {
            if (spec == null || !GetMusicEnabled())
                return;

            try
            {
                if (_loadedSpec != spec || _activeRealInstance == null || _activeRealInstance.IsDisposed)
                {
                    StopReal();
                    if (_activeRealInstance != null)
                    {
                        try { _activeRealInstance.Dispose(); } catch { }
                        _activeRealInstance = null;
                    }
                    _musicContent.Unload();
                    _loadedSpec = null;

                    SoundEffect sfx = _musicContent.Load<SoundEffect>(spec.AssetName);
                    SoundEffectInstance inst = sfx.CreateInstance();
                    inst.IsLooped = spec.IsLooped;
                    _activeRealInstance = inst;
                    _loadedSpec = spec;
                    Console.WriteLine("[PortMaster] LazyMusic loaded: " + spec.AssetName);
                }

                UpdateActiveVolume();
                if (_activeRealInstance.State != SoundState.Playing)
                {
                    _activeRealInstance.Play();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PortMaster] LazyMusic PlaySpec error (" + spec.AssetName + "): " + ex.Message);
            }
        }

        private static void UpdateActiveVolume()
        {
            if (_activeRealInstance != null && !_activeRealInstance.IsDisposed && _loadedSpec != null)
            {
                float vol = MathHelper.Clamp(_loadedSpec.BaseVolume * GetMusicVolume() * GetFader(), 0f, 1f);
                _activeRealInstance.Volume = vol;
            }
        }

        private static TrackSpec ResolveToken(SoundEffectInstance tok)
        {
            if (tok == null) return null;
            return TokenToSpec.TryGetValue(tok, out TrackSpec s) ? s : null;
        }

        public static bool Update(GameTime gameTime)
        {
            if (!_active) return false;

            float timeScale = (float)_fTimeScale.GetValue(null);
            float elapsed = (float)gameTime.ElapsedGameTime.TotalSeconds * timeScale;
            _fElapsed.SetValue(null, elapsed);

            bool transitioning = (bool)_fTransitioning.GetValue(null);
            bool fadingOut = (bool)_fFadingOut.GetValue(null);
            bool fadingIn = (bool)_fFadingIn.GetValue(null);
            bool fadingToNothing = (bool)_fFadingToNothing.GetValue(null);
            float fader = GetFader();

            if (transitioning)
            {
                if (fadingOut)
                {
                    fader -= elapsed * 0.5f;
                    if (fader <= 0f)
                    {
                        fader = 0f;
                        SetFader(0f);
                        StopReal();
                        SoundEffectInstance nextTok = (SoundEffectInstance)_fOnDeck.GetValue(null);
                        _fCurrentTrack.SetValue(null, nextTok);
                        PlaySpec(ResolveToken(nextTok));
                        _fFadingOut.SetValue(null, false);
                        _fFadingIn.SetValue(null, true);
                    }
                    else
                    {
                        SetFader(fader);
                    }
                }
                else if (fadingIn)
                {
                    SoundEffectInstance curTok = (SoundEffectInstance)_fCurrentTrack.GetValue(null);
                    if (_activeRealInstance == null || _activeRealInstance.IsDisposed || _activeRealInstance.State != SoundState.Playing)
                    {
                        PlaySpec(ResolveToken(curTok));
                    }
                    fader += elapsed * 0.5f;
                    if (fader >= 1f)
                    {
                        SetFader(1f);
                        _fFadingIn.SetValue(null, false);
                        _fFadingOut.SetValue(null, false);
                        _fTransitioning.SetValue(null, false);
                    }
                    else
                    {
                        SetFader(fader);
                    }
                }
            }

            if (fadingToNothing)
            {
                fader = GetFader() - elapsed * 0.5f;
                if (fader <= 0f)
                {
                    SetFader(0f);
                    _fFadingToNothing.SetValue(null, false);
                    StopReal();
                }
                else
                {
                    SetFader(fader);
                }
            }

            UpdateActiveVolume();
            return true;
        }

        public static bool StopCurrentTrack()
        {
            if (!_active) return false;
            StopReal();
            return true;
        }

        public static bool SwapTrack(SoundEffectInstance target)
        {
            if (!_active) return false;
            if (GetMusicEnabled())
            {
                _fFadingToNothing.SetValue(null, false);
                _fOnDeck.SetValue(null, target);
                _fTransitioning.SetValue(null, true);
                _fFadingOut.SetValue(null, true);
            }
            return true;
        }

        public static bool StartTrackFadeIn(SoundEffectInstance target)
        {
            if (!_active) return false;
            if (GetMusicEnabled())
            {
                _fCurrentTrack.SetValue(null, target);
                _fFadingToNothing.SetValue(null, false);
                _fOnDeck.SetValue(null, target);
                SetFader(0f);
                _fTransitioning.SetValue(null, true);
                _fFadingOut.SetValue(null, true);
                PlaySpec(ResolveToken(target));
            }
            return true;
        }

        public static bool StartTrackNoFadeIn(SoundEffectInstance target)
        {
            if (!_active) return false;
            if (GetMusicEnabled())
            {
                _fCurrentTrack.SetValue(null, target);
                _fFadingToNothing.SetValue(null, false);
                _fOnDeck.SetValue(null, target);
                SetFader(1f);
                _fTransitioning.SetValue(null, false);
                _fFadingOut.SetValue(null, false);
                PlaySpec(ResolveToken(target));
            }
            return true;
        }

        public static bool PlayNamed(string fieldName, bool setCurrent, bool resetFader, bool stopPrevFirst, bool skipIfAlreadyCurrent)
        {
            if (!_active) return false;
            if (!NameToSpec.TryGetValue(fieldName, out TrackSpec spec)) return true;

            if (skipIfAlreadyCurrent)
            {
                SoundEffectInstance cur = (SoundEffectInstance)_fCurrentTrack.GetValue(null);
                if (cur == spec.Token)
                    return true;
            }
            if (stopPrevFirst)
            {
                StopReal();
            }
            if (resetFader)
            {
                SetFader(1f);
                _fFadingToNothing.SetValue(null, false);
                _fTransitioning.SetValue(null, false);
                _fFadingOut.SetValue(null, false);
                _fFadingIn.SetValue(null, false);
            }
            if (setCurrent)
            {
                _fCurrentTrack.SetValue(null, spec.Token);
            }
            if (spec.TrackEnumValue >= 0)
            {
                object enumVal = Enum.ToObject(_fCurrentTrackName.FieldType, spec.TrackEnumValue);
                _fCurrentTrackName.SetValue(null, enumVal);
            }
            PlaySpec(spec);
            return true;
        }

        public static bool StopNamed(string fieldName)
        {
            if (!_active) return false;
            if (NameToSpec.TryGetValue(fieldName, out TrackSpec spec) && _loadedSpec == spec)
            {
                StopReal();
            }
            return true;
        }
    }
}
