using System;
using System.Collections.Generic;
using System.IO;
using Concentus;
using Godot;

namespace ReplayReviewer;

// Decode just the selected speaker. Keep gaps between talk spurts out of PCM storage.
internal sealed class VoiceTrack
{
    internal sealed record Clip(int Ms, AudioStreamWav Stream)
    {
        public double End => Ms + Stream.GetLength() * 1000;
    }
    readonly List<Clip> clips = new();
    Clip active;
    public int Samples { get; private set; }

    public VoiceTrack(List<VoicePacket> packets)
    {
        using var decoder = OpusCodecFactory.CreateDecoder(48000, 1);
        var pcm = new short[5760];
        using var buffer = new MemoryStream();
        int start = 0, previous = -1;
        void Flush()
        {
            if (buffer.Length == 0) return;
            clips.Add(new(start, new AudioStreamWav
            {
                Format = AudioStreamWav.FormatEnum.Format16Bits,
                Stereo = false, MixRate = 48000, Data = buffer.ToArray()
            }));
            buffer.SetLength(0);
        }
        foreach (var packet in packets)
        {
            if (previous < 0 || packet.Ms - previous > 160)
            {
                Flush();
                start = packet.Ms;
                decoder.ResetState();
            }
            int count = decoder.Decode(packet.Bytes, pcm, pcm.Length, false);
            if (count <= 0) throw new InvalidDataException("Opus 解码失败");
            buffer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan(0, count)));
            Samples += count;
            previous = packet.Ms;
        }
        Flush();
    }

    public void Sync(AudioStreamPlayer audio, double ms, double speed, bool seek)
    {
        var next = active;
        if (next == null || ms < next.Ms || ms >= next.End)
            next = clips.Find(c => c.Ms <= ms && c.End > ms);
        if (next == null) { if (audio.Playing) audio.Stop(); active = null; return; }
        audio.PitchScale = (float)speed;
        double offset = (ms - next.Ms) / 1000;
        if (next != active || seek || !audio.Playing || Math.Abs(audio.GetPlaybackPosition() - offset) > .18 * speed)
        {
            active = next;
            audio.Stream = next.Stream;
            audio.Play((float)offset);
        }
    }
}
