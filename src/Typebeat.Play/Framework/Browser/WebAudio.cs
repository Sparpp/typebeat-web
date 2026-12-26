// The framework's audio components backed by the Web Audio API in place of BASS.
// Tracks and samples are decoded by the browser and played from AudioBuffers. Positions are
// computed from the audio context's output clock, so they follow what is heard.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using ManagedBass;
using ManagedBass.Fx;
using osu.Framework.Audio;
using osu.Framework.Audio.Mixing;
using osu.Framework.Audio.Sample;
using osu.Framework.Audio.Track;
using osu.Framework.Utils;

namespace osu.Framework.Platform.Browser
{
    internal static partial class WebAudio
    {
        private const string module = "audio";

        [JSImport("now", module)]
        private static partial double nowNative();

        private static bool hasFrameNow;
        private static double frameNow;

        internal static void BeginFrame(double now)
        {
            frameNow = now;
            hasFrameNow = true;
        }

        internal static void EndFrame() => hasFrameNow = false;

        internal static double Now() => hasFrameNow ? frameNow : nowNative();

        [JSImport("decode", module)]
        private static partial int decode([JSMarshalAs<JSType.MemoryView>] Span<byte> data);

        [JSImport("decodeFrom", module)]
        private static partial int decodeFrom(string address, bool signedIn);

        [JSImport("release", module)]
        private static partial void release(int buffer);

        [JSImport("createMixer", module)]
        internal static partial int CreateMixer(int parent);

        [JSImport("setMixerEffects", module)]
        internal static partial void SetMixerEffects(int mixer, double[] effects);

        [JSImport("disposeMixer", module)]
        internal static partial void DisposeMixer(int mixer);

        [JSImport("createVoice", module)]
        internal static partial int CreateVoice(int buffer, int mixer, bool analyse, double gain);

        [JSImport("playVoice", module)]
        internal static partial double PlayVoice(int voice, double offset, double rate, bool loop, double loopStart);

        [JSImport("stopVoice", module)]
        internal static partial void StopVoice(int voice);

        [JSImport("setVoice", module)]
        internal static partial void SetVoice(int voice, double volume, double balance, double rate);

        [JSImport("setVoiceMixer", module)]
        internal static partial void SetVoiceMixer(int voice, int mixer);

        [JSImport("disposeVoice", module)]
        internal static partial void DisposeVoice(int voice);

        [JSImport("amplitudes", module)]
        private static partial void amplitudes(int voice, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);

        private static readonly Dictionary<int, Action<double>> pending = new Dictionary<int, Action<double>>();

        private static readonly Dictionary<int, LateFile> songs = new Dictionary<int, LateFile>();

        /// <summary>
        /// Starts decoding encoded audio. <paramref name="decoded"/> receives the length in milliseconds, or -1 if
        /// the browser could not decode it.
        /// </summary>
        internal static int Decode(byte[] data, Action<double> decoded)
        {
            int id = decode(data);
            pending[id] = decoded;
            return id;
        }

        /// <summary>
        /// Starts fetching a song from the site and decoding it, both in the page. <paramref name="decoded"/> receives the
        /// length in milliseconds, or -1 if the song could not be had or decoded.
        /// </summary>
        internal static int DecodeFrom(LateFile song, Action<double> decoded)
        {
            song.Failed = false;
            song.Received = 0;

            int id = decodeFrom(song.Address, song.SignedIn);
            pending[id] = decoded;
            songs[id] = song;
            return id;
        }

        [JSExport]
        internal static void Received(int buffer, double bytes)
        {
            if (songs.TryGetValue(buffer, out var song))
                song.Received = (long)bytes;
        }

        [JSExport]
        internal static void Decoded(int buffer, double seconds)
        {
            if (songs.Remove(buffer, out var song))
                song.Failed = seconds < 0;

            if (pending.Remove(buffer, out var callback))
                callback(seconds < 0 ? -1 : seconds * 1000);
        }

        /// <summary>Lets go of a buffer, or of what is still being fetched or decoded for it.</summary>
        internal static void Release(int buffer)
        {
            pending.Remove(buffer);
            songs.Remove(buffer);
            release(buffer);
        }

        private static readonly float[] amplitude_data = new float[ChannelAmplitudes.AMPLITUDES_SIZE + 2];

        internal static ChannelAmplitudes Amplitudes(int voice)
        {
            amplitudes(voice, MemoryMarshal.AsBytes(amplitude_data.AsSpan()));

            var frequencies = new float[ChannelAmplitudes.AMPLITUDES_SIZE];
            Array.Copy(amplitude_data, 2, frequencies, 0, frequencies.Length);
            return new ChannelAmplitudes(amplitude_data[0], amplitude_data[1], frequencies);
        }

        internal static byte[] ReadAll(Stream stream)
        {
            if (stream is MemoryStream memory)
                return memory.ToArray();

            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    /// <summary>
    /// A song and the volume its map gives it (1 is the file as it is). The page scales the samples and cuts off what
    /// passes full level, as the game's ScaledAudio does with BASS.
    /// </summary>
    public sealed class GainedAudio : MemoryStream
    {
        public readonly double Gain;

        internal readonly LateFile? Late;

        public GainedAudio(Stream song, double gain)
            : base(WebAudio.ReadAll(song), false)
        {
            Gain = gain;
            Late = (song as LateSong)?.File;
        }
    }

    internal sealed class WebAudioMixer : AudioMixer
    {
        internal readonly int Id;

        private readonly List<IEffectParameter> effects = new List<IEffectParameter>();

        public WebAudioMixer(AudioMixer? fallbackMixer, string identifier)
            : base(fallbackMixer, identifier)
        {
            Id = WebAudio.CreateMixer(0);
        }

        public override void AddEffect(IEffectParameter effect, int priority = 0) => EnqueueAction(() =>
        {
            if (effects.Contains(effect)) return;

            effects.Add(effect);
            push();
        });

        public override void RemoveEffect(IEffectParameter effect) => EnqueueAction(() =>
        {
            if (effects.Remove(effect)) push();
        });

        public override void UpdateEffect(IEffectParameter effect) => EnqueueAction(push);

        /// <summary>
        /// Sends the effect chain as groups of four numbers: kind, frequency, Q and gain. The game only
        /// uses BASS FX's biquad filters (the pause and fail low pass), which Web Audio has natively.
        /// </summary>
        private void push()
        {
            var values = new List<double>();

            foreach (var effect in effects)
            {
                if (effect is not BQFParameters filter) continue;

                values.Add((int)filter.lFilter);
                values.Add(filter.fCenter);
                values.Add(float.IsNaN(filter.fQ) || filter.fQ <= 0 ? 0.7071 : filter.fQ);
                values.Add(filter.fGain);
            }

            WebAudio.SetMixerEffects(Id, values.ToArray());
        }

        protected override void AddInternal(IAudioChannel channel) => (channel as IWebAudioChannel)?.SetMixer(Id);

        protected override void RemoveInternal(IAudioChannel channel)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (!IsDisposed) WebAudio.DisposeMixer(Id);
            base.Dispose(disposing);
        }
    }

    internal interface IWebAudioChannel
    {
        void SetMixer(int mixer);
    }

    internal sealed class TrackWebAudio : Track, IWebAudioChannel
    {
        private int buffer;
        private int voice;
        private int mixer;

        private volatile bool isLoaded;
        public override bool IsLoaded => isLoaded;

        // A song which could not be fetched is no song to wait for, or to hand on to another difficulty.
        private bool hasFailed;
        public override bool IsDummyDevice => hasFailed;

        private bool isPlayed;
        private bool isRunning;
        private bool hasCompleted;

        /// <summary>The track position, in milliseconds, at <see cref="startedAt"/> (audio clock seconds).</summary>
        private double startPosition;

        private double startedAt;
        private double playbackRate = 1;
        private bool sounding;

        private double currentTime;
        private ChannelAmplitudes cachedAmplitudes;
        private bool amplitudesValid;

        public TrackWebAudio(Stream data, string name)
            : base(name)
        {
            double gain = (data as GainedAudio)?.Gain ?? 1;
            LateFile? late = (data as LateSong)?.File ?? (data as GainedAudio)?.Late;
            byte[] bytes = late == null ? WebAudio.ReadAll(data) : Array.Empty<byte>();
            data.Dispose();

            buffer = late == null ? WebAudio.Decode(bytes, decoded) : WebAudio.DecodeFrom(late, decoded);

            void decoded(double length)
            {
                if (IsDisposed)
                    return;

                if (length < 0)
                {
                    hasFailed = late != null;
                    return;
                }

                Length = length;
                voice = WebAudio.CreateVoice(buffer, mixer, true, gain);
                isLoaded = true;
                OnStateChanged();
                if (isPlayed) startVoice();
            }
        }

        void IWebAudioChannel.SetMixer(int id)
        {
            mixer = id;
            if (voice != 0) WebAudio.SetVoiceMixer(voice, id);
        }

        private double effectiveRate
        {
            get
            {
                double rate = AggregateFrequency.Value * AggregateTempo.Value;
                return rate > 0 ? rate : 0;
            }
        }

        private double position(double now)
        {
            if (!sounding) return startPosition;

            double pos = startPosition + Math.Max(0, now - startedAt) * 1000 * playbackRate;

            if (Looping && Length > 0 && pos >= Length)
            {
                double loopStart = Math.Clamp(RestartPoint, 0, Length);
                double span = Length - loopStart;
                pos = span > 0 ? loopStart + (pos - loopStart) % span : loopStart;
            }

            return pos;
        }

        private void startVoice()
        {
            if (!isLoaded || hasCompleted) return;

            playbackRate = effectiveRate;
            startedAt = WebAudio.PlayVoice(voice, startPosition / 1000, playbackRate, Looping, RestartPoint / 1000);
            sounding = true;
        }

        private void stopVoice()
        {
            if (!sounding) return;

            startPosition = position(WebAudio.Now());
            sounding = false;
            if (voice != 0) WebAudio.StopVoice(voice);
        }

        protected override void UpdateState()
        {
            base.UpdateState();
            amplitudesValid = false;

            if (!isLoaded)
            {
                currentTime = startPosition;
                return;
            }

            double now = WebAudio.Now();
            double pos = position(now);

            if (sounding && !Looping && pos >= Length)
            {
                pos = Length;
                startPosition = Length;
                sounding = false;
                WebAudio.StopVoice(voice);

                hasCompleted = true;
                isRunning = false;
                RaiseCompleted();
            }

            currentTime = Math.Min(pos, Length);
        }

        internal override void OnStateChanged()
        {
            base.OnStateChanged();

            if (voice == 0) return;

            WebAudio.SetVoice(voice, AggregateVolume.Value, AggregateBalance.Value, effectiveRate);

            double rate = effectiveRate;

            if (sounding && !Precision.AlmostEquals(rate, playbackRate))
            {
                double now = WebAudio.Now();
                startPosition = position(now);
                startedAt = now;
                playbackRate = rate;
            }
        }

        public override bool Looping
        {
            get => base.Looping;
            set
            {
                if (base.Looping == value) return;

                base.Looping = value;

                if (sounding)
                    EnqueueAction(() =>
                    {
                        stopVoice();
                        startVoice();
                    });
            }
        }

        public override double CurrentTime => currentTime;
        public override bool IsRunning => isRunning;
        public override bool HasCompleted => hasCompleted;

        public override void Start() => StartAsync();

        public override Task StartAsync() => EnqueueAction(() =>
        {
            if (hasCompleted || isRunning) return;

            isRunning = isPlayed = true;
            startVoice();
        });

        public override void Stop() => StopAsync();

        public override Task StopAsync() => EnqueueAction(() =>
        {
            stopVoice();
            isRunning = isPlayed = false;
        });

        public override bool Seek(double seek)
        {
            SeekAsync(seek);
            return seek >= 0 && (Length == 0 || seek <= Length);
        }

        public override Task<bool> SeekAsync(double seek)
        {
            double clamped = Math.Clamp(seek, 0, Length > 0 ? Length : double.MaxValue);

            EnqueueAction(() =>
            {
                bool wasSounding = sounding;

                if (wasSounding)
                {
                    sounding = false;
                    WebAudio.StopVoice(voice);
                }

                startPosition = clamped;
                currentTime = clamped;

                if (Length == 0 || clamped < Length)
                    hasCompleted = false;

                if (wasSounding || (isRunning && isLoaded))
                    startVoice();
            });

            return Task.FromResult(clamped == seek);
        }

        public override ChannelAmplitudes CurrentAmplitudes
        {
            get
            {
                if (voice == 0 || !sounding)
                    return ChannelAmplitudes.Empty;

                if (!amplitudesValid)
                {
                    cachedAmplitudes = WebAudio.Amplitudes(voice);
                    amplitudesValid = true;
                }

                return cachedAmplitudes;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed) return;

            if (voice != 0) WebAudio.DisposeVoice(voice);
            if (buffer != 0) WebAudio.Release(buffer);

            voice = buffer = 0;
            sounding = isRunning = false;

            base.Dispose(disposing);
        }
    }

    internal sealed class SampleWebAudioFactory : AudioCollectionManager<AdjustableAudioComponent>
    {
        public string Name { get; }
        internal int Buffer { get; private set; }
        public double Length { get; private set; }

        private bool decoded;
        public override bool IsLoaded => decoded;

        private readonly AudioMixer mixer;

        public SampleWebAudioFactory(byte[] data, string name, AudioMixer mixer)
        {
            Name = name;
            this.mixer = mixer;

            int id = 0;
            id = WebAudio.Decode(data, length =>
            {
                if (length < 0)
                {
                    WebAudio.Release(id);
                    return;
                }

                Length = length;
                Buffer = id;
                decoded = true;
            });
        }

        public Sample CreateSample() => new SampleWebAudio(this, mixer) { OnPlay = sample => AddItem(sample) };

        protected override void Dispose(bool disposing)
        {
            if (!IsDisposed && Buffer != 0) WebAudio.Release(Buffer);
            base.Dispose(disposing);
        }
    }

    internal sealed class SampleWebAudio : Sample
    {
        private readonly SampleWebAudioFactory factory;
        private readonly AudioMixer mixer;

        internal SampleWebAudio(SampleWebAudioFactory factory, AudioMixer mixer)
            : base(factory.Name)
        {
            this.factory = factory;
            this.mixer = mixer;
        }

        public override bool IsLoaded => factory.IsLoaded;
        public override double Length => factory.Length;

        internal int Buffer => factory.Buffer;

        protected override SampleChannel CreateChannel()
        {
            var channel = new SampleChannelWebAudio(this);
            mixer.Add(channel);
            return channel;
        }
    }

    internal sealed class SampleChannelWebAudio : SampleChannel, IWebAudioChannel
    {
        private readonly SampleWebAudio sample;
        private int voice;
        private int mixer;
        private double endsAt;
        private bool playing;

        public SampleChannelWebAudio(SampleWebAudio sample)
            : base(sample.Name)
        {
            this.sample = sample;
        }

        void IWebAudioChannel.SetMixer(int id)
        {
            mixer = id;
            if (voice != 0) WebAudio.SetVoiceMixer(voice, id);
        }

        public override void Play()
        {
            base.Play();

            EnqueueAction(() =>
            {
                if (sample.Buffer == 0) return;

                if (voice == 0)
                    voice = WebAudio.CreateVoice(sample.Buffer, mixer, false, 1);

                double rate = rateNow;
                WebAudio.SetVoice(voice, AggregateVolume.Value, AggregateBalance.Value, rate);
                double startedAt = WebAudio.PlayVoice(voice, 0, rate, Looping, 0);

                playing = true;
                endsAt = Looping || rate <= 0 ? double.MaxValue : startedAt + sample.Length / 1000 / rate;
            });
        }

        public override void Stop()
        {
            base.Stop();

            EnqueueAction(() =>
            {
                if (voice != 0) WebAudio.StopVoice(voice);
                playing = false;
            });
        }

        private double rateNow
        {
            get
            {
                double rate = AggregateFrequency.Value * AggregateTempo.Value;
                return rate > 0 ? rate : 0;
            }
        }

        protected override void UpdateState()
        {
            base.UpdateState();

            if (playing && endsAt != double.MaxValue && WebAudio.Now() >= endsAt)
                playing = false;
        }

        internal override void OnStateChanged()
        {
            base.OnStateChanged();

            if (voice != 0)
                WebAudio.SetVoice(voice, AggregateVolume.Value, AggregateBalance.Value, rateNow);
        }

        public override bool Playing => playing;

        public override bool Looping
        {
            get => base.Looping;
            set
            {
                base.Looping = value;
                if (!value && playing) endsAt = WebAudio.Now();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!IsDisposed && voice != 0)
            {
                WebAudio.DisposeVoice(voice);
                voice = 0;
            }

            base.Dispose(disposing);
        }
    }
}
