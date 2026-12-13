using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

public sealed class ComparisonCapture : MonoBehaviour
{
    private Session active;
    private MixerMeasurement mixer;
    private int muted;

    public bool IsMuting => Volatile.Read(ref muted) != 0;

    public MixerMeasurement MeasureMixer()
    {
        var measurement = new MixerMeasurement();
        Volatile.Write(ref mixer, measurement);
        return measurement;
    }

    public Session Arm(int blockSize, int blockCount)
    {
        var capture = new Session(blockSize, blockCount);
        Volatile.Write(ref active, capture);
        return capture;
    }

    private void OnAudioFilterRead(float[] data, int channels)
    {
        try
        {
            Volatile.Read(ref mixer)?.ObserveBlock();
            Volatile.Read(ref active)?.ReadMixedBlock(data, channels);
        }
        finally
        {
            // Silence the device output after spatialization and capture, including during CPU runs.
            Array.Clear(data, 0, data.Length);
            if (muted == 0)
                Volatile.Write(ref muted, 1);
        }
    }

    public sealed class MixerMeasurement
    {
        private int blocks;
        private int stopping;
        private int complete;
        private Snapshot start;
        private Snapshot end;

        public void Stop() => Volatile.Write(ref stopping, 1);
        public bool Complete => Volatile.Read(ref complete) != 0;

        internal void ObserveBlock()
        {
            if (complete != 0)
                return;
            if (blocks++ == 0)
                start = ReadThread();
            if (Volatile.Read(ref stopping) == 0)
                return;
            end = ReadThread();
            Volatile.Write(ref complete, 1);
        }

        public void Save(string path)
        {
            if (!Complete || !start.Valid || !end.Valid || start.Id != end.Id || blocks < 30 ||
                end.Timestamp <= start.Timestamp || end.CpuTicks < start.CpuTicks || end.Cycles <= start.Cycles)
                throw new InvalidOperationException("Could not measure one stable Windows audio mixer thread.");
            double seconds = (end.Timestamp - start.Timestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
            double cpuSeconds = (end.CpuTicks - start.CpuTicks) / (double)TimeSpan.TicksPerSecond;
            ulong cycles = end.Cycles - start.Cycles;
            double cyclesPerBlock = cycles / (double)(blocks - 1);
            File.WriteAllText(path, "wall_s,cpu_s,one_core_pct,blocks,cycles_per_block,thread_id\n" +
                FormattableString.Invariant($"{seconds:R},{cpuSeconds:R},{100 * cpuSeconds / seconds:R},{blocks - 1},{cyclesPerBlock:R},{start.Id}\n"));
        }

        private readonly struct Snapshot
        {
            public readonly bool Valid;
            public readonly uint Id;
            public readonly long Timestamp;
            public readonly long CpuTicks;
            public readonly ulong Cycles;

            public Snapshot(bool valid, long cpuTicks, ulong cycles)
            {
                Valid = valid;
                Id = GetCurrentThreadId();
                Timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                CpuTicks = cpuTicks;
                Cycles = cycles;
            }
        }

        private static Snapshot ReadThread()
        {
            IntPtr thread = GetCurrentThread();
            bool timeRead = GetThreadTimes(thread, out _, out _, out long kernel, out long user);
            bool cyclesRead = QueryThreadCycleTime(thread, out ulong cycles);
            return new Snapshot(timeRead && cyclesRead, kernel + user, cycles);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll")]
        private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited,
            out long kernel, out long user);

        [DllImport("kernel32.dll")]
        private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    }

    public sealed class Session
    {
        private readonly float[] samples;
        private readonly double[] blockTimes;
        private readonly int framesPerBlock;
        private int blocksWritten;
        private int error;

        internal Session(int blockSize, int blockCount)
        {
            framesPerBlock = blockSize;
            blockTimes = new double[blockCount];
            samples = new float[blockSize * blockCount * 2];
        }

        public bool Complete
        {
            get
            {
                if (Volatile.Read(ref error) != 0)
                    throw new InvalidOperationException("Listener capture did not receive the expected stereo blocks.");
                return Volatile.Read(ref blocksWritten) == blockTimes.Length;
            }
        }

        internal void ReadMixedBlock(float[] data, int channels)
        {
            int block = blocksWritten;
            if (block >= blockTimes.Length)
                return;
            if (channels != 2 || data.Length != framesPerBlock * channels)
            {
                Volatile.Write(ref error, 1);
                return;
            }

            blockTimes[block] = AudioSettings.dspTime;
            Array.Copy(data, 0, samples, block * data.Length, data.Length);
            Volatile.Write(ref blocksWritten, block + 1);
        }

        public void Save(string path, int sampleRate)
        {
            using (var wav = new BinaryWriter(File.Create(path + ".wav")))
            {
                int bytes = samples.Length * sizeof(float);
                wav.Write(0x46464952); // RIFF
                wav.Write(36 + bytes);
                wav.Write(0x45564157); // WAVE
                wav.Write(0x20746d66); // fmt
                wav.Write(16);
                wav.Write((short)3); // IEEE float
                wav.Write((short)2);
                wav.Write(sampleRate);
                wav.Write(sampleRate * 8);
                wav.Write((short)8);
                wav.Write((short)32);
                wav.Write(0x61746164); // data
                wav.Write(bytes);
                var buffer = new byte[bytes];
                Buffer.BlockCopy(samples, 0, buffer, 0, bytes);
                wav.Write(buffer);
            }

            using var timeline = new StreamWriter(path + "_blocks.csv");
            timeline.WriteLine("first_sample,dsp_time_s");
            for (int i = 0; i < blockTimes.Length; i++)
                timeline.WriteLine(FormattableString.Invariant($"{i * framesPerBlock},{blockTimes[i]:R}"));
        }
    }
}
