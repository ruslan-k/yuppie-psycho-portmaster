using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using game.actor;
using game.camera;
using game.sound;
using game.sprite;
using Microsoft.Xna.Framework;
using NVorbis;

namespace YuppieAudio
{
    /// <summary>
    /// Open-source OpenAL + NVorbis implementation of game.sound.ISoundPlayer
    /// replacing proprietary FMOD Core for cross-platform ARM64 Linux / PortMaster builds.
    /// </summary>
    public sealed class OpenALSoundPlayer : ISoundPlayer
    {
        private const float DistanceFactor = 48f;
        private const float RolloffScale = 0.5f;
        private const float ListenerOffsetZ = -50f;
        private const int MaxCachedSfxBuffers = 96;
        private const int StreamBufferCount = 4;
        private const int StreamChunkSamples = 32768; // float samples (~0.37s stereo @ 44.1kHz)

        private readonly object _alLock = new object();
        private IntPtr _device = IntPtr.Zero;
        private IntPtr _context = IntPtr.Zero;
        private volatile bool _initialized;
        private volatile bool _disposed;
        private Thread _streamThread;

        private readonly ConcurrentQueue<Action> _mainThreadCallbacks = new ConcurrentQueue<Action>();
        private readonly Random _rng = new Random();

        // SFX buffer cache (LRU by file path)
        private sealed class SfxBuffer
        {
            public string Key;
            public uint BufferId;
            public int Channels;
            public int SampleRate;
            public long LastUsedTick;
        }
        private readonly Dictionary<string, SfxBuffer> _sfxCache = new Dictionary<string, SfxBuffer>(StringComparer.OrdinalIgnoreCase);
        private long _useTick;

        // Active SFX instances
        private sealed class SfxInstance
        {
            public string Channel;
            public SoundFx Sound;
            public Sprite SourceSprite;
            public SfxBuffer Buffer;
            public uint SourceId;
            public int RemainingLoops; // -1 = infinite, 0 = none left, >0 = repeats remaining
            public bool Paused;
            public bool PausedByAll;
            public Action FinishedCallback;
            public Vector3 LastPos;
        }
        private readonly Dictionary<string, SfxInstance> _activeSfx = new Dictionary<string, SfxInstance>();
        private readonly HashSet<(string spriteId, string soundId)> _prevented = new HashSet<(string, string)>();

        // Streaming channel (used for Music1, Music2, Ambient1, Ambient2)
        private sealed class StreamChannel
        {
            public readonly object Sync = new object();
            public string Name;
            public uint SourceId;
            public uint[] Buffers = new uint[StreamBufferCount];

            public VorbisReader Reader;
            public Stream FileStream;
            public string NextFilePath;      // For intro -> main transition
            public bool NextFileObfuscated;
            public int RemainingLoops;       // -1 = infinite, 0 = play once, N = N extra loops
            public bool Active;
            public bool Paused;
            public bool EofReached;
            public float Gain;

            // Fade state (updated on main thread)
            public bool Fading;
            public float FadeStartGain;
            public float FadeTargetGain;
            public double FadeElapsedMs;
            public double FadeDurationMs;
            public bool StopAfterFade;
            public Action FadeDoneCallback;

            // Playback metadata
            public MusicPlay CurrentMusic;
            public MusicPlay ChainedMusic;
            public Action ChainedCallback;
            public AmbientPlay CurrentAmbient;
            public float AmbientGlobalFactor = 1f;
            public float AmbientRolloffFactor = 1f;
            public Action FinishedCallback;
        }

        private StreamChannel _music1;
        private StreamChannel _music2;
        private StreamChannel _ambient1;
        private StreamChannel _ambient2;
        private StreamChannel[] _allStreams;

        private readonly float[] _decodeFloatBuf = new float[StreamChunkSamples];
        private readonly short[] _decodePcmBuf = new short[StreamChunkSamples];

        private Vector3 _listenerPos = new Vector3(0f, 0f, 100f);
        private bool _dirtyMusicVolume;
        private bool _dirtySoundVolume;

        public bool Initialize()
        {
            if (_initialized)
                return true;

            try
            {
                lock (_alLock)
                {
                    _device = OpenALNative.alcOpenDevice(IntPtr.Zero);
                    if (_device == IntPtr.Zero)
                    {
                        Console.Error.WriteLine("[YuppieAudio] Failed to open OpenAL device.");
                        return false;
                    }

                    _context = OpenALNative.alcCreateContext(_device, IntPtr.Zero);
                    if (_context == IntPtr.Zero || !OpenALNative.alcMakeContextCurrent(_context))
                    {
                        Console.Error.WriteLine("[YuppieAudio] Failed to create/activate OpenAL context.");
                        ShutdownOpenAL();
                        return false;
                    }

                    OpenALNative.alDistanceModel(OpenALNative.AL_INVERSE_DISTANCE_CLAMPED);
                    OpenALNative.alListenerf(OpenALNative.AL_GAIN, 1.0f);
                    OpenALNative.alListener3f(OpenALNative.AL_POSITION, 0f, 0f, 100f);
                    OpenALNative.alListenerfv(OpenALNative.AL_ORIENTATION, new[] { 0f, 0f, -1f, 0f, 1f, 0f });

                    _music1 = CreateStreamChannel(SoundMusicComponent.CHANNEL_MUSIC_1);
                    _music2 = CreateStreamChannel(SoundMusicComponent.CHANNEL_MUSIC_2);
                    _ambient1 = CreateStreamChannel(SoundMusicComponent.CHANNEL_AMBIENT_1);
                    _ambient2 = CreateStreamChannel(SoundMusicComponent.CHANNEL_AMBIENT_2);
                    _allStreams = new[] { _music1, _music2, _ambient1, _ambient2 };
                }

                _initialized = true;
                _streamThread = new Thread(StreamWorkerLoop)
                {
                    IsBackground = true,
                    Name = "YuppieAudioStream",
                    Priority = ThreadPriority.AboveNormal
                };
                _streamThread.Start();

                AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
                Console.WriteLine("[YuppieAudio] Initialized OpenAL + NVorbis audio player.");
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[YuppieAudio] Initialization failed: {ex}");
                ShutdownOpenAL();
                return false;
            }
        }

        private StreamChannel CreateStreamChannel(string name)
        {
            var ch = new StreamChannel { Name = name };
            var src = new uint[1];
            OpenALNative.alGenSources(1, src);
            ch.SourceId = src[0];
            OpenALNative.alSourcei(ch.SourceId, OpenALNative.AL_SOURCE_RELATIVE, 1);
            OpenALNative.alSource3f(ch.SourceId, OpenALNative.AL_POSITION, 0f, 0f, 0f);
            OpenALNative.alGenBuffers(StreamBufferCount, ch.Buffers);
            return ch;
        }

        private void Shutdown()
        {
            if (_disposed) return;
            _disposed = true;
            _initialized = false;
            try { _streamThread?.Join(500); } catch { }
            ShutdownOpenAL();
        }

        private void ShutdownOpenAL()
        {
            lock (_alLock)
            {
                try
                {
                    if (_allStreams != null)
                    {
                        foreach (var ch in _allStreams)
                        {
                            if (ch == null) continue;
                            lock (ch.Sync)
                            {
                                CloseReaderLocked(ch);
                                if (ch.SourceId != 0)
                                {
                                    OpenALNative.alSourceStop(ch.SourceId);
                                    OpenALNative.alSourcei(ch.SourceId, OpenALNative.AL_BUFFER, 0);
                                    OpenALNative.alDeleteSources(1, new[] { ch.SourceId });
                                    ch.SourceId = 0;
                                }
                                if (ch.Buffers != null)
                                {
                                    OpenALNative.alDeleteBuffers(ch.Buffers.Length, ch.Buffers);
                                    ch.Buffers = null;
                                }
                            }
                        }
                    }

                    foreach (var sfx in _activeSfx.Values)
                        DeleteSourceUnsafe(sfx.SourceId);
                    _activeSfx.Clear();

                    foreach (var buf in _sfxCache.Values)
                        if (buf.BufferId != 0)
                            OpenALNative.alDeleteBuffers(1, new[] { buf.BufferId });
                    _sfxCache.Clear();

                    if (_context != IntPtr.Zero)
                    {
                        OpenALNative.alcMakeContextCurrent(IntPtr.Zero);
                        OpenALNative.alcDestroyContext(_context);
                        _context = IntPtr.Zero;
                    }
                    if (_device != IntPtr.Zero)
                    {
                        OpenALNative.alcCloseDevice(_device);
                        _device = IntPtr.Zero;
                    }
                }
                catch { }
            }
        }

        // ==================== Background Streaming Thread ====================

        private void StreamWorkerLoop()
        {
            while (!_disposed)
            {
                try
                {
                    if (_allStreams != null)
                    {
                        foreach (var ch in _allStreams)
                            PumpStreamChannel(ch);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[YuppieAudio] Stream worker error: {ex.Message}");
                }
                Thread.Sleep(20);
            }
        }

        private void PumpStreamChannel(StreamChannel ch)
        {
            lock (ch.Sync)
            {
                if (!ch.Active || ch.Paused || ch.SourceId == 0)
                    return;

                int processed;
                int state;
                lock (_alLock)
                {
                    OpenALNative.alGetSourcei(ch.SourceId, OpenALNative.AL_BUFFERS_PROCESSED, out processed);
                    OpenALNative.alGetSourcei(ch.SourceId, OpenALNative.AL_SOURCE_STATE, out state);
                }

                if (processed > 0)
                {
                    var unqueued = new uint[processed];
                    lock (_alLock)
                    {
                        OpenALNative.alSourceUnqueueBuffers(ch.SourceId, processed, unqueued);
                    }

                    for (int i = 0; i < processed; i++)
                    {
                        if (!ch.EofReached && FillBufferLocked(ch, unqueued[i]))
                        {
                            lock (_alLock)
                            {
                                OpenALNative.alSourceQueueBuffers(ch.SourceId, 1, new[] { unqueued[i] });
                            }
                        }
                    }
                }

                // Check if playback stopped
                int queued;
                lock (_alLock)
                {
                    OpenALNative.alGetSourcei(ch.SourceId, OpenALNative.AL_BUFFERS_QUEUED, out queued);
                    OpenALNative.alGetSourcei(ch.SourceId, OpenALNative.AL_SOURCE_STATE, out state);
                }

                if (state != OpenALNative.AL_PLAYING && !ch.Paused)
                {
                    if (queued > 0 && !ch.EofReached)
                    {
                        // Recover from buffer underrun
                        lock (_alLock) { OpenALNative.alSourcePlay(ch.SourceId); }
                    }
                    else if (ch.EofReached && queued == 0)
                    {
                        // Track completely finished
                        ch.Active = false;
                        CloseReaderLocked(ch);

                        var chained = ch.ChainedMusic;
                        var chainedCb = ch.ChainedCallback;
                        var finishedCb = ch.FinishedCallback;
                        ch.ChainedMusic = null;
                        ch.ChainedCallback = null;
                        ch.FinishedCallback = null;

                        if (chained != null)
                        {
                            _mainThreadCallbacks.Enqueue(() => Play(chained, 0, chainedCb));
                        }
                        else
                        {
                            if (ch == _music1)
                                _mainThreadCallbacks.Enqueue(() =>
                                {
                                    if (ReferenceEquals(SoundMusicComponent.Instance.PlayingMusicChannel1, ch.CurrentMusic))
                                        SoundMusicComponent.Instance.PlayingMusicChannel1 = null;
                                    finishedCb?.Invoke();
                                });
                            else if (ch == _music2)
                                _mainThreadCallbacks.Enqueue(() =>
                                {
                                    if (ReferenceEquals(SoundMusicComponent.Instance.PlayingMusicChannel2, ch.CurrentMusic))
                                        SoundMusicComponent.Instance.PlayingMusicChannel2 = null;
                                    finishedCb?.Invoke();
                                });
                            else if (ch == _ambient1)
                                _mainThreadCallbacks.Enqueue(() =>
                                {
                                    if (ReferenceEquals(SoundMusicComponent.Instance.PlayingAmbientChannel1, ch.CurrentAmbient))
                                        SoundMusicComponent.Instance.PlayingAmbientChannel1 = null;
                                    finishedCb?.Invoke();
                                });
                            else if (ch == _ambient2)
                                _mainThreadCallbacks.Enqueue(() =>
                                {
                                    if (ReferenceEquals(SoundMusicComponent.Instance.PlayingAmbientChannel2, ch.CurrentAmbient))
                                        SoundMusicComponent.Instance.PlayingAmbientChannel2 = null;
                                    finishedCb?.Invoke();
                                });
                            else if (finishedCb != null)
                                _mainThreadCallbacks.Enqueue(finishedCb);
                        }
                    }
                }
            }
        }

        private unsafe bool FillBufferLocked(StreamChannel ch, uint bufferId)
        {
            if (ch.Reader == null)
            {
                ch.EofReached = true;
                return false;
            }

            int totalRead = 0;
            int targetChannels = ch.Reader.Channels;
            int targetRate = ch.Reader.SampleRate;

            while (totalRead < StreamChunkSamples)
            {
                int n = ch.Reader.ReadSamples(_decodeFloatBuf, totalRead, StreamChunkSamples - totalRead);
                if (n > 0)
                {
                    totalRead += n;
                    continue;
                }

                // Current Vorbis stream hit EOF
                if (!string.IsNullOrEmpty(ch.NextFilePath))
                {
                    // Seamless intro -> main switch
                    string nextPath = ch.NextFilePath;
                    bool nextObf = ch.NextFileObfuscated;
                    ch.NextFilePath = null;
                    if (!OpenReaderLocked(ch, nextPath, nextObf))
                    {
                        ch.EofReached = true;
                        break;
                    }
                    // If main track has different format than intro, flush current buffer first
                    if (ch.Reader.Channels != targetChannels || ch.Reader.SampleRate != targetRate)
                    {
                        if (totalRead > 0) break;
                        targetChannels = ch.Reader.Channels;
                        targetRate = ch.Reader.SampleRate;
                    }
                    continue;
                }

                if (ch.RemainingLoops < 0)
                {
                    // Infinite loop
                    ch.Reader.SamplePosition = 0;
                    continue;
                }

                if (ch.RemainingLoops > 0)
                {
                    ch.RemainingLoops--;
                    ch.Reader.SamplePosition = 0;
                    continue;
                }

                ch.EofReached = true;
                break;
            }

            if (totalRead <= 0)
                return false;

            ConvertFloatToPcm16(_decodeFloatBuf, _decodePcmBuf, totalRead);
            int alFormat = targetChannels == 1 ? OpenALNative.AL_FORMAT_MONO16 : OpenALNative.AL_FORMAT_STEREO16;
            fixed (short* ptr = _decodePcmBuf)
            {
                lock (_alLock)
                {
                    OpenALNative.alBufferData(bufferId, alFormat, ptr, totalRead * sizeof(short), targetRate);
                }
            }
            return true;
        }

        private bool OpenReaderLocked(StreamChannel ch, string path, bool obfuscated)
        {
            CloseReaderLocked(ch);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;

            try
            {
                bool fixHdr = obfuscated || path.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);
                ch.FileStream = new OggHeaderFixStream(path, fixHdr);
                ch.Reader = new VorbisReader(ch.FileStream, closeOnDispose: false);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[YuppieAudio] Failed to open stream '{path}': {ex.Message}");
                CloseReaderLocked(ch);
                return false;
            }
        }

        private static void CloseReaderLocked(StreamChannel ch)
        {
            try { ch.Reader?.Dispose(); } catch { }
            ch.Reader = null;
            try { ch.FileStream?.Dispose(); } catch { }
            ch.FileStream = null;
        }

        private void StopStreamChannel(StreamChannel ch)
        {
            lock (ch.Sync)
            {
                ch.Active = false;
                ch.Paused = false;
                ch.Fading = false;
                ch.StopAfterFade = false;
                ch.FadeDoneCallback = null;
                ch.ChainedMusic = null;
                ch.ChainedCallback = null;
                ch.FinishedCallback = null;
                ch.NextFilePath = null;
                ch.EofReached = true;

                lock (_alLock)
                {
                    if (ch.SourceId != 0)
                    {
                        OpenALNative.alSourceStop(ch.SourceId);
                        OpenALNative.alSourcei(ch.SourceId, OpenALNative.AL_BUFFER, 0);
                    }
                }
                CloseReaderLocked(ch);
            }
        }

        private bool StartStreamChannel(
            StreamChannel ch,
            string firstPath,
            bool firstObfuscated,
            string nextPath,
            bool nextObfuscated,
            int loopCount,
            float initialGain,
            Action finishedCallback)
        {
            lock (ch.Sync)
            {
                // Stop previous playback on this channel cleanly
                ch.Active = false;
                ch.Paused = false;
                ch.EofReached = false;
                ch.NextFilePath = nextPath;
                ch.NextFileObfuscated = nextObfuscated;
                ch.RemainingLoops = loopCount;
                ch.FinishedCallback = finishedCallback;
                ch.ChainedMusic = null;
                ch.ChainedCallback = null;
                ch.Gain = Math.Clamp(initialGain, 0f, 1f);

                lock (_alLock)
                {
                    OpenALNative.alSourceStop(ch.SourceId);
                    OpenALNative.alSourcei(ch.SourceId, OpenALNative.AL_BUFFER, 0);
                }

                if (!OpenReaderLocked(ch, firstPath, firstObfuscated))
                    return false;

                var toQueue = new List<uint>(StreamBufferCount);
                for (int i = 0; i < StreamBufferCount; i++)
                {
                    if (FillBufferLocked(ch, ch.Buffers[i]))
                        toQueue.Add(ch.Buffers[i]);
                    if (ch.EofReached)
                        break;
                }

                if (toQueue.Count == 0)
                {
                    CloseReaderLocked(ch);
                    return false;
                }

                lock (_alLock)
                {
                    OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, ch.Gain);
                    OpenALNative.alSourceQueueBuffers(ch.SourceId, toQueue.Count, toQueue.ToArray());
                    OpenALNative.alSourcePlay(ch.SourceId);
                }

                ch.Active = true;
                return true;
            }
        }

        // ==================== Main Thread Update ====================

        public void Update(GameTime gameTime)
        {
            if (!_initialized) return;

            double dtMs = gameTime?.ElapsedGameTime.TotalMilliseconds ?? 16.667;
            if (dtMs < 0) dtMs = 0;
            if (dtMs > 250) dtMs = 250;

            var smc = SoundMusicComponent.Instance;

            // Update 3D listener from Camera
            try
            {
                var cam = Camera.Get();
                if (cam != null)
                {
                    var frame = cam.Frame;
                    _listenerPos = new Vector3(frame.CenterX, frame.CenterY, smc.CameraHeight + ListenerOffsetZ);
                    lock (_alLock)
                    {
                        OpenALNative.alListener3f(OpenALNative.AL_POSITION, _listenerPos.X, _listenerPos.Y, _listenerPos.Z);
                    }
                }
            }
            catch { }

            // Update music fades & volume
            UpdateMusicChannel(_music1, dtMs, smc.MaxMusicVolume, _dirtyMusicVolume);
            UpdateMusicChannel(_music2, dtMs, smc.MaxMusicVolume, _dirtyMusicVolume);
            _dirtyMusicVolume = false;

            // Update ambient rolloff & fades
            UpdateAmbientChannel(_ambient1, smc.PlayingAmbientChannel1, dtMs, smc.MaxSoundVolume);
            UpdateAmbientChannel(_ambient2, smc.PlayingAmbientChannel2, dtMs, smc.MaxSoundVolume);

            // Update active SFX: 3D positions, looping, completion, volume
            UpdateActiveSfx(smc.MaxSoundVolume, _dirtySoundVolume);
            _dirtySoundVolume = false;

            // Drain queued main-thread callbacks
            while (_mainThreadCallbacks.TryDequeue(out var cb))
            {
                try { cb(); }
                catch (Exception ex) { Console.Error.WriteLine($"[YuppieAudio] Callback error: {ex.Message}"); }
            }
        }

        private void UpdateMusicChannel(StreamChannel ch, double dtMs, float maxMusicVol, bool forceVol)
        {
            Action fadeDoneCb = null;
            bool clearPlaying = false;

            lock (ch.Sync)
            {
                if (!ch.Active) return;

                if (ch.Fading)
                {
                    ch.FadeElapsedMs += dtMs;
                    float t = ch.FadeDurationMs <= 0 ? 1f : (float)Math.Clamp(ch.FadeElapsedMs / ch.FadeDurationMs, 0.0, 1.0);
                    float currentFactor = ch.FadeStartGain + (ch.FadeTargetGain - ch.FadeStartGain) * t;
                    float gain = Math.Clamp(currentFactor * maxMusicVol, 0f, 1f);
                    ch.Gain = gain;
                    lock (_alLock) { OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, gain); }

                    if (t >= 1f)
                    {
                        ch.Fading = false;
                        fadeDoneCb = ch.FadeDoneCallback;
                        ch.FadeDoneCallback = null;
                        if (ch.StopAfterFade)
                        {
                            ch.StopAfterFade = false;
                            clearPlaying = true;
                        }
                    }
                }
                else if (forceVol && ch.CurrentMusic != null)
                {
                    float gain = Math.Clamp(ch.CurrentMusic.Volume * maxMusicVol, 0f, 1f);
                    ch.Gain = gain;
                    lock (_alLock) { OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, gain); }
                }
            }

            if (clearPlaying)
            {
                StopStreamChannel(ch);
                if (ch == _music1) SoundMusicComponent.Instance.PlayingMusicChannel1 = null;
                else if (ch == _music2) SoundMusicComponent.Instance.PlayingMusicChannel2 = null;
            }
            fadeDoneCb?.Invoke();
        }

        private void UpdateAmbientChannel(StreamChannel ch, AmbientPlay ambient, double dtMs, float maxSoundVol)
        {
            bool stopNow = false;
            lock (ch.Sync)
            {
                if (!ch.Active) return;

                if (ambient != null)
                    ch.AmbientRolloffFactor = ComputeAmbientRolloff(ambient);

                float targetGain = Math.Clamp(ch.AmbientGlobalFactor * ch.AmbientRolloffFactor * maxSoundVol, 0f, 1f);

                if (ch.Fading)
                {
                    ch.FadeElapsedMs += dtMs;
                    float t = ch.FadeDurationMs <= 0 ? 1f : (float)Math.Clamp(ch.FadeElapsedMs / ch.FadeDurationMs, 0.0, 1.0);
                    float gain = Math.Clamp(ch.FadeStartGain * (1f - t), 0f, 1f);
                    ch.Gain = gain;
                    lock (_alLock) { OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, gain); }
                    if (t >= 1f)
                    {
                        ch.Fading = false;
                        if (ch.StopAfterFade) stopNow = true;
                    }
                }
                else if (Math.Abs(ch.Gain - targetGain) > 0.002f)
                {
                    ch.Gain = targetGain;
                    lock (_alLock) { OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, targetGain); }
                }
            }

            if (stopNow)
            {
                StopStreamChannel(ch);
                if (ch == _ambient1) SoundMusicComponent.Instance.PlayingAmbientChannel1 = null;
                else if (ch == _ambient2) SoundMusicComponent.Instance.PlayingAmbientChannel2 = null;
            }
        }

        private static float ComputeAmbientRolloff(AmbientPlay ambient)
        {
            if (ambient?.Source == null)
                return 1f;

            try
            {
                var cam = Camera.Get();
                if (cam == null) return 1f;
                var frame = cam.Frame;
                float dx = (int)ambient.Source.CenterX - (int)frame.CenterX;
                float dy = (int)frame.CenterY - (int)ambient.Source.CenterY;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dist < ambient.MaxRadius)
                    return 1f;
                if (dist > ambient.MinRadius)
                    return 0f;
                int span = ambient.MinRadius - ambient.MaxRadius;
                if (span <= 0) return 1f;
                return Math.Clamp(1f - (dist - ambient.MaxRadius) / span, 0f, 1f);
            }
            catch
            {
                return 1f;
            }
        }

        private void UpdateActiveSfx(float maxSoundVol, bool forceVol)
        {
            if (_activeSfx.Count == 0) return;

            List<string> finishedKeys = null;
            List<Action> callbacks = null;

            foreach (var kv in _activeSfx)
            {
                var inst = kv.Value;
                if (inst.Paused) continue;

                int state;
                lock (_alLock)
                {
                    OpenALNative.alGetSourcei(inst.SourceId, OpenALNative.AL_SOURCE_STATE, out state);
                }

                if (state == OpenALNative.AL_STOPPED)
                {
                    if (inst.RemainingLoops > 0)
                    {
                        inst.RemainingLoops--;
                        lock (_alLock) { OpenALNative.alSourcePlay(inst.SourceId); }
                    }
                    else
                    {
                        finishedKeys ??= new List<string>();
                        finishedKeys.Add(kv.Key);
                        if (inst.FinishedCallback != null)
                        {
                            callbacks ??= new List<Action>();
                            callbacks.Add(inst.FinishedCallback);
                        }
                        continue;
                    }
                }

                // Update 3D position / gain
                if (inst.SourceSprite != null)
                {
                    var pos = GetSpriteSoundPos(inst.SourceSprite);
                    inst.LastPos = pos;
                    ApplySfxSpatialAndGain(inst, maxSoundVol);
                }
                else if (forceVol)
                {
                    float gain = Math.Clamp(inst.Sound.MaxVolume * maxSoundVol, 0f, 1f);
                    lock (_alLock) { OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_GAIN, gain); }
                }
            }

            if (finishedKeys != null)
            {
                foreach (var k in finishedKeys)
                {
                    if (_activeSfx.Remove(k, out var inst))
                    {
                        lock (_alLock) { DeleteSourceUnsafe(inst.SourceId); }
                    }
                }
            }

            if (callbacks != null)
            {
                foreach (var cb in callbacks)
                {
                    try { cb(); }
                    catch (Exception ex) { Console.Error.WriteLine($"[YuppieAudio] SFX callback error: {ex.Message}"); }
                }
            }
        }

        private static Vector3 GetSpriteSoundPos(Sprite sprite)
        {
            if (sprite is Actor actor && actor.Zones != null && actor.Zones.Count > 0)
            {
                var z = actor.Zones[0];
                return new Vector3(z.CenterX, z.CenterY, 0f);
            }
            return new Vector3(sprite.X + sprite.WidthMid, sprite.Y + sprite.HeightMid, 0f);
        }

        private void ApplySfxSpatialAndGain(SfxInstance inst, float maxSoundVol)
        {
            float baseGain = Math.Clamp(inst.Sound.MaxVolume * maxSoundVol, 0f, 1f);
            if (inst.SourceSprite == null)
            {
                lock (_alLock)
                {
                    OpenALNative.alSourcei(inst.SourceId, OpenALNative.AL_SOURCE_RELATIVE, 1);
                    OpenALNative.alSource3f(inst.SourceId, OpenALNative.AL_POSITION, 0f, 0f, 0f);
                    OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_GAIN, baseGain);
                }
                return;
            }

            if (inst.Buffer.Channels == 1)
            {
                // Native OpenAL 3D spatialization + inverse distance clamped matching FMOD
                lock (_alLock)
                {
                    OpenALNative.alSourcei(inst.SourceId, OpenALNative.AL_SOURCE_RELATIVE, 0);
                    OpenALNative.alSource3f(inst.SourceId, OpenALNative.AL_POSITION, inst.LastPos.X, inst.LastPos.Y, inst.LastPos.Z);
                    OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_REFERENCE_DISTANCE, DistanceFactor);
                    OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_ROLLOFF_FACTOR, RolloffScale);
                    OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_GAIN, baseGain);
                }
            }
            else
            {
                // Stereo buffers aren't 3D-attenuated by OpenAL spec; apply exact FMOD inverse-distance attenuation
                float dist = Vector3.Distance(inst.LastPos, _listenerPos);
                float atten = dist <= DistanceFactor
                    ? 1f
                    : DistanceFactor / (DistanceFactor + RolloffScale * (dist - DistanceFactor));
                lock (_alLock)
                {
                    OpenALNative.alSourcei(inst.SourceId, OpenALNative.AL_SOURCE_RELATIVE, 1);
                    OpenALNative.alSource3f(inst.SourceId, OpenALNative.AL_POSITION, 0f, 0f, 0f);
                    OpenALNative.alSourcef(inst.SourceId, OpenALNative.AL_GAIN, Math.Clamp(baseGain * atten, 0f, 1f));
                }
            }
        }

        // ==================== ISoundPlayer: Lifecycle ====================

        public void Reset()
        {
            // Matches FMODPlayer.Reset() (no-op)
        }

        public void StopAll(bool fadeOut)
        {
            int fadeMs = fadeOut ? SoundMusicComponent.DEFAULT_FADE_OUT : 0;
            StopMusic(SoundMusicComponent.CHANNEL_MUSIC_1, fadeMs, null);
            StopMusic(SoundMusicComponent.CHANNEL_MUSIC_2, fadeMs, null);
            StopAllSounds();
            StopAmbientByChannel(SoundMusicComponent.CHANNEL_AMBIENT_1, fadeOut);
            StopAmbientByChannel(SoundMusicComponent.CHANNEL_AMBIENT_2, fadeOut);
        }

        // ==================== ISoundPlayer: SFX ====================

        public void LoadSounds(ICollection<string> ids)
        {
            if (!_initialized || ids == null) return;
            foreach (var id in ids)
            {
                var sfx = SoundMusicComponent.Instance.GetSound(id);
                if (sfx != null && sfx.IsExisting)
                    GetOrLoadSfxBuffer(sfx);
            }
        }

        private unsafe SfxBuffer GetOrLoadSfxBuffer(SoundFx sound)
        {
            string key = sound.FileName;
            if (_sfxCache.TryGetValue(key, out var cached))
            {
                cached.LastUsedTick = ++_useTick;
                return cached;
            }

            if (string.IsNullOrEmpty(sound.Path) || !File.Exists(sound.Path))
                return null;

            try
            {
                short[] pcm;
                int channels;
                int sampleRate;
                using (var fs = new FileStream(sound.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new VorbisReader(fs, closeOnDispose: false))
                {
                    channels = reader.Channels;
                    sampleRate = reader.SampleRate;
                    int estSamples = (int)Math.Min(Math.Max(reader.TotalSamples * channels, 4096), 44100 * 2 * 60);
                    var all = new List<short>(estSamples);
                    var fbuf = new float[16384];
                    var sbuf = new short[16384];
                    int n;
                    while ((n = reader.ReadSamples(fbuf, 0, fbuf.Length)) > 0)
                    {
                        ConvertFloatToPcm16(fbuf, sbuf, n);
                        for (int i = 0; i < n; i++) all.Add(sbuf[i]);
                    }
                    pcm = all.ToArray();
                }

                EvictSfxCacheIfNeeded();

                var bufIds = new uint[1];
                int alFormat = channels == 1 ? OpenALNative.AL_FORMAT_MONO16 : OpenALNative.AL_FORMAT_STEREO16;
                lock (_alLock)
                {
                    OpenALNative.alGenBuffers(1, bufIds);
                    fixed (short* ptr = pcm)
                    {
                        OpenALNative.alBufferData(bufIds[0], alFormat, ptr, pcm.Length * sizeof(short), sampleRate);
                    }
                }

                var entry = new SfxBuffer
                {
                    Key = key,
                    BufferId = bufIds[0],
                    Channels = channels,
                    SampleRate = sampleRate,
                    LastUsedTick = ++_useTick
                };
                _sfxCache[key] = entry;
                return entry;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[YuppieAudio] Failed to load SFX '{sound.Path}': {ex.Message}");
                return null;
            }
        }

        private void EvictSfxCacheIfNeeded()
        {
            if (_sfxCache.Count < MaxCachedSfxBuffers) return;

            var inUse = new HashSet<uint>(_activeSfx.Values.Select(s => s.Buffer.BufferId));
            var victim = _sfxCache.Values
                .Where(b => !inUse.Contains(b.BufferId))
                .OrderBy(b => b.LastUsedTick)
                .FirstOrDefault();

            if (victim != null)
            {
                _sfxCache.Remove(victim.Key);
                lock (_alLock) { OpenALNative.alDeleteBuffers(1, new[] { victim.BufferId }); }
            }
        }

        public void Play(SoundFx sound, Sprite sourceSprite, string channel, int loopCount, Action finishedCallback)
        {
            if (!_initialized || sound == null || !SoundMusicComponent.Instance.PlaySounds)
                return;

            string spriteId = sourceSprite?.Id ?? "";
            if (IsSoundPrevented(spriteId, sound.Name ?? ""))
                return;

            if (!sound.IsExisting)
                return;

            string channelName;
            if (!string.IsNullOrEmpty(channel))
            {
                StopSound(channel);
                channelName = channel;
            }
            else
            {
                do
                {
                    channelName = sound.FileName + _rng.Next(10000);
                } while (_activeSfx.ContainsKey(channelName));
            }

            var buf = GetOrLoadSfxBuffer(sound);
            if (buf == null) return;

            var srcIds = new uint[1];
            lock (_alLock)
            {
                OpenALNative.alGenSources(1, srcIds);
                if (srcIds[0] == 0) return;
                OpenALNative.alSourcei(srcIds[0], OpenALNative.AL_BUFFER, (int)buf.BufferId);
                OpenALNative.alSourcei(srcIds[0], OpenALNative.AL_LOOPING, loopCount < 0 ? 1 : 0);
            }

            var inst = new SfxInstance
            {
                Channel = channelName,
                Sound = sound,
                SourceSprite = sourceSprite,
                Buffer = buf,
                SourceId = srcIds[0],
                RemainingLoops = loopCount,
                FinishedCallback = loopCount < 0 ? null : finishedCallback,
                LastPos = sourceSprite != null ? GetSpriteSoundPos(sourceSprite) : Vector3.Zero
            };

            ApplySfxSpatialAndGain(inst, SoundMusicComponent.Instance.MaxSoundVolume);
            lock (_alLock) { OpenALNative.alSourcePlay(inst.SourceId); }
            _activeSfx[channelName] = inst;
        }

        public void Stop(SoundFx sound, Sprite source)
        {
            if (!_initialized || sound == null) return;

            var toRemove = new List<string>();
            foreach (var kv in _activeSfx)
            {
                var inst = kv.Value;
                if (source == null)
                {
                    if (Equals(inst.Sound, sound) && inst.SourceSprite == null)
                        toRemove.Add(kv.Key);
                }
                else
                {
                    if (Equals(inst.SourceSprite, source) &&
                        (Equals(inst.Sound, sound) || kv.Key.StartsWith(sound.FileName, StringComparison.Ordinal)))
                        toRemove.Add(kv.Key);
                }
            }

            foreach (var k in toRemove)
                RemoveAndDeleteSfx(k);
        }

        public void Stop(Sprite source)
        {
            if (!_initialized || source == null) return;
            var toRemove = _activeSfx.Where(kv => Equals(kv.Value.SourceSprite, source)).Select(kv => kv.Key).ToList();
            foreach (var k in toRemove)
                RemoveAndDeleteSfx(k);
        }

        public void Pause(Sprite source)
        {
            if (!_initialized || source == null) return;
            foreach (var inst in _activeSfx.Values)
            {
                if (Equals(inst.SourceSprite, source) && !inst.Paused)
                {
                    inst.Paused = true;
                    lock (_alLock) { OpenALNative.alSourcePause(inst.SourceId); }
                }
            }
        }

        public bool IsSoundPlayingForSprite(SoundFx sound, Sprite source)
        {
            if (!_initialized || sound == null || source == null) return false;
            foreach (var inst in _activeSfx.Values)
            {
                if (Equals(inst.SourceSprite, source) && Equals(inst.Sound, sound) && !inst.Paused)
                {
                    int state;
                    lock (_alLock) { OpenALNative.alGetSourcei(inst.SourceId, OpenALNative.AL_SOURCE_STATE, out state); }
                    if (state == OpenALNative.AL_PLAYING) return true;
                }
            }
            return false;
        }

        public bool IsSoundChannelPlaying(string channel)
        {
            if (!_initialized || string.IsNullOrEmpty(channel)) return false;
            if (!_activeSfx.TryGetValue(channel, out var inst) || inst.Paused) return false;
            int state;
            lock (_alLock) { OpenALNative.alGetSourcei(inst.SourceId, OpenALNative.AL_SOURCE_STATE, out state); }
            return state == OpenALNative.AL_PLAYING;
        }

        public void StopSound(string channel)
        {
            if (!_initialized || string.IsNullOrEmpty(channel)) return;
            RemoveAndDeleteSfx(channel);
        }

        public void StopAllSounds()
        {
            if (!_initialized) return;
            foreach (var inst in _activeSfx.Values)
            {
                lock (_alLock) { DeleteSourceUnsafe(inst.SourceId); }
            }
            _activeSfx.Clear();
        }

        public void PauseStopAllSounds()
        {
            if (!_initialized) return;
            foreach (var inst in _activeSfx.Values)
            {
                if (!inst.Paused)
                {
                    inst.Paused = true;
                    inst.PausedByAll = true;
                    lock (_alLock) { OpenALNative.alSourcePause(inst.SourceId); }
                }
            }
        }

        public void PauseStartAllSounds()
        {
            if (!_initialized) return;
            foreach (var inst in _activeSfx.Values)
            {
                if (inst.PausedByAll)
                {
                    inst.Paused = false;
                    inst.PausedByAll = false;
                    lock (_alLock) { OpenALNative.alSourcePlay(inst.SourceId); }
                }
            }
        }

        public void PreventSoundPlaying(SoundFx sound, string source, Boolean clear)
        {
            string spriteId = source ?? "";
            string soundId = sound?.Name ?? "";
            if (clear)
                _prevented.RemoveWhere(t => t.spriteId == spriteId && t.soundId == soundId);
            else
                _prevented.Add((spriteId, soundId));
        }

        private bool IsSoundPrevented(string spriteId, string soundId)
        {
            if (_prevented.Count == 0) return false;
            foreach (var p in _prevented)
            {
                if (p.spriteId == spriteId && string.IsNullOrEmpty(p.soundId)) return true;
                if (string.IsNullOrEmpty(p.spriteId) && p.soundId == soundId) return true;
                if (p.spriteId == spriteId && p.soundId == soundId) return true;
            }
            return false;
        }

        public void ClearPreventSounds()
        {
            _prevented.Clear();
        }

        public void ClearUnusedSounds()
        {
            if (!_initialized) return;
            var inUse = new HashSet<uint>(_activeSfx.Values.Select(s => s.Buffer.BufferId));
            var unused = _sfxCache.Where(kv => !inUse.Contains(kv.Value.BufferId)).Select(kv => kv.Key).ToList();
            foreach (var k in unused)
            {
                var buf = _sfxCache[k];
                _sfxCache.Remove(k);
                lock (_alLock) { OpenALNative.alDeleteBuffers(1, new[] { buf.BufferId }); }
            }
        }

        public void UpdateSoundVolume()
        {
            _dirtySoundVolume = true;
        }

        private void RemoveAndDeleteSfx(string channel)
        {
            if (_activeSfx.Remove(channel, out var inst))
            {
                lock (_alLock) { DeleteSourceUnsafe(inst.SourceId); }
            }
        }

        private static void DeleteSourceUnsafe(uint sourceId)
        {
            if (sourceId == 0) return;
            OpenALNative.alSourceStop(sourceId);
            OpenALNative.alSourcei(sourceId, OpenALNative.AL_BUFFER, 0);
            OpenALNative.alDeleteSources(1, new[] { sourceId });
        }

        // ==================== ISoundPlayer: Music ====================

        private StreamChannel GetMusicChannel(string channelName)
        {
            return channelName == SoundMusicComponent.CHANNEL_MUSIC_2 ? _music2 : _music1;
        }

        public void Play(MusicPlay musicPlay, int fadeInTime, Action finishedCallback)
        {
            if (!_initialized || musicPlay?.Music == null || !SoundMusicComponent.Instance.PlayMusic)
                return;

            var ch = GetMusicChannel(musicPlay.Channel);
            var smc = SoundMusicComponent.Instance;
            var currentPlaying = ch == _music2 ? smc.PlayingMusicChannel2 : smc.PlayingMusicChannel1;

            lock (ch.Sync)
            {
                if (ch.Active && currentPlaying != null && currentPlaying.Equals(musicPlay))
                {
                    if (ch.Fading && ch.StopAfterFade)
                    {
                        // Abort fadeout and restore volume
                        ch.Fading = false;
                        ch.StopAfterFade = false;
                        ch.FadeDoneCallback = null;
                        float g = Math.Clamp(musicPlay.Volume * smc.MaxMusicVolume, 0f, 1f);
                        ch.Gain = g;
                        lock (_alLock) { OpenALNative.alSourcef(ch.SourceId, OpenALNative.AL_GAIN, g); }
                    }
                    return;
                }
            }

            StopStreamChannel(ch);

            if (ch == _music2) smc.PlayingMusicChannel2 = musicPlay;
            else smc.PlayingMusicChannel1 = musicPlay;

            var m = musicPlay.Music;
            string firstPath = m.HasIntro ? m.FileIntroPath : m.FileMainPath;
            string nextPath = m.HasIntro ? m.FileMainPath : null;
            int loops = musicPlay.Loop ? -1 : 0;
            float targetVol = musicPlay.Volume;
            float initialGain = fadeInTime > 0 ? 0f : Math.Clamp(targetVol * smc.MaxMusicVolume, 0f, 1f);

            lock (ch.Sync)
            {
                ch.CurrentMusic = musicPlay;
            }

            if (StartStreamChannel(ch, firstPath, m.Obfuscated, nextPath, m.Obfuscated, loops, initialGain, musicPlay.Loop ? null : finishedCallback))
            {
                musicPlay.Paused = false;
                if (fadeInTime > 0)
                {
                    lock (ch.Sync)
                    {
                        ch.Fading = true;
                        ch.FadeStartGain = 0f;
                        ch.FadeTargetGain = targetVol;
                        ch.FadeElapsedMs = 0;
                        ch.FadeDurationMs = fadeInTime;
                        ch.StopAfterFade = false;
                        ch.FadeDoneCallback = null;
                    }
                }
            }
        }

        public void ChainMusic(MusicPlay musicPlay, Action finishedCallback)
        {
            if (!_initialized || musicPlay?.Music == null || !SoundMusicComponent.Instance.PlayMusic)
                return;

            var ch = GetMusicChannel(musicPlay.Channel);
            bool playing;
            lock (ch.Sync)
            {
                playing = ch.Active;
                if (playing)
                {
                    ch.RemainingLoops = 0;
                    ch.ChainedMusic = musicPlay;
                    ch.ChainedCallback = finishedCallback;
                }
            }

            if (!playing)
                Play(musicPlay, 0, finishedCallback);
        }

        public void StopMusic(string channel, int fadeOutTime, Action callback)
        {
            if (!_initialized)
            {
                callback?.Invoke();
                return;
            }

            var ch = GetMusicChannel(channel);
            bool isPlaying;
            lock (ch.Sync) { isPlaying = ch.Active; }

            if (!isPlaying)
            {
                if (ch == _music2) SoundMusicComponent.Instance.PlayingMusicChannel2 = null;
                else SoundMusicComponent.Instance.PlayingMusicChannel1 = null;
                callback?.Invoke();
                return;
            }

            if (fadeOutTime > 0)
            {
                float maxVol = Math.Max(0.0001f, SoundMusicComponent.Instance.MaxMusicVolume);
                lock (ch.Sync)
                {
                    ch.Fading = true;
                    ch.FadeStartGain = ch.Gain / maxVol;
                    ch.FadeTargetGain = 0f;
                    ch.FadeElapsedMs = 0;
                    ch.FadeDurationMs = fadeOutTime;
                    ch.StopAfterFade = true;
                    ch.FadeDoneCallback = callback;
                    ch.ChainedMusic = null;
                    ch.ChainedCallback = null;
                    ch.FinishedCallback = null;
                }
            }
            else
            {
                StopStreamChannel(ch);
                if (ch == _music2) SoundMusicComponent.Instance.PlayingMusicChannel2 = null;
                else SoundMusicComponent.Instance.PlayingMusicChannel1 = null;
                callback?.Invoke();
            }
        }

        public void PauseMusic(string channel)
        {
            if (!_initialized) return;
            var ch = GetMusicChannel(channel);
            lock (ch.Sync)
            {
                if (!ch.Active || ch.Paused) return;
                ch.Paused = true;
                if (ch.CurrentMusic != null) ch.CurrentMusic.Paused = true;
                lock (_alLock) { OpenALNative.alSourcePause(ch.SourceId); }
            }
        }

        public void ResumeMusic(string channel)
        {
            if (!_initialized) return;
            var ch = GetMusicChannel(channel);
            lock (ch.Sync)
            {
                if (!ch.Active || !ch.Paused) return;
                ch.Paused = false;
                if (ch.CurrentMusic != null) ch.CurrentMusic.Paused = false;
                lock (_alLock) { OpenALNative.alSourcePlay(ch.SourceId); }
            }
        }

        public bool IsMusicChannelPlaying(string channel)
        {
            if (!_initialized) return false;
            var ch = GetMusicChannel(channel);
            lock (ch.Sync) { return ch.Active && !ch.Paused; }
        }

        public void UpdateMusicVolume()
        {
            _dirtyMusicVolume = true;
        }

        // ==================== ISoundPlayer: Ambient ====================

        private StreamChannel GetAmbientChannel(string channelName)
        {
            return channelName == SoundMusicComponent.CHANNEL_AMBIENT_2 ? _ambient2 : _ambient1;
        }

        public void Play(AmbientPlay ambient, Action finishedCallback)
        {
            if (!_initialized || ambient?.Ambient == null || !SoundMusicComponent.Instance.PlayAmbients)
                return;

            var ch = GetAmbientChannel(ambient.Channel);
            var smc = SoundMusicComponent.Instance;
            var current = ch == _ambient2 ? smc.PlayingAmbientChannel2 : smc.PlayingAmbientChannel1;

            lock (ch.Sync)
            {
                if (ch.Active && current != null && current.Ambient != null &&
                    current.Ambient.Name == ambient.Ambient.Name && !ch.StopAfterFade)
                {
                    return;
                }
            }

            StopStreamChannel(ch);

            float rolloff = ComputeAmbientRolloff(ambient);
            float initialGain = Math.Clamp(ambient.MaxVolume * rolloff * smc.MaxSoundVolume, 0f, 1f);

            lock (ch.Sync)
            {
                ch.CurrentAmbient = ambient;
                ch.AmbientGlobalFactor = ambient.MaxVolume;
                ch.AmbientRolloffFactor = rolloff;
            }

            if (ch == _ambient2) smc.PlayingAmbientChannel2 = ambient;
            else smc.PlayingAmbientChannel1 = ambient;

            StartStreamChannel(
                ch,
                ambient.Ambient.Path,
                false,
                null,
                false,
                ambient.Loop,
                initialGain,
                ambient.Loop < 0 ? null : finishedCallback);
        }

        public void Stop(AmbientPlay ambientPlay, bool fadeout)
        {
            if (!_initialized || ambientPlay == null) return;
            StopAmbientByChannel(ambientPlay.Channel, fadeout);
        }

        private void StopAmbientByChannel(string channel, bool fadeout)
        {
            var ch = GetAmbientChannel(channel);
            bool active;
            lock (ch.Sync) { active = ch.Active; }
            if (!active)
            {
                if (ch == _ambient2) SoundMusicComponent.Instance.PlayingAmbientChannel2 = null;
                else SoundMusicComponent.Instance.PlayingAmbientChannel1 = null;
                return;
            }

            if (fadeout)
            {
                lock (ch.Sync)
                {
                    ch.Fading = true;
                    ch.FadeStartGain = ch.Gain;
                    ch.FadeTargetGain = 0f;
                    ch.FadeElapsedMs = 0;
                    ch.FadeDurationMs = 500;
                    ch.StopAfterFade = true;
                    ch.FinishedCallback = null;
                }
            }
            else
            {
                StopStreamChannel(ch);
                if (ch == _ambient2) SoundMusicComponent.Instance.PlayingAmbientChannel2 = null;
                else SoundMusicComponent.Instance.PlayingAmbientChannel1 = null;
            }
        }

        // ==================== PCM Conversion Helper ====================

        private static void ConvertFloatToPcm16(float[] src, short[] dst, int count)
        {
            for (int i = 0; i < count; i++)
            {
                float v = src[i];
                if (v >= 1.0f) dst[i] = short.MaxValue;
                else if (v <= -1.0f) dst[i] = short.MinValue;
                else dst[i] = (short)(v * 32767f);
            }
        }
    }
}
