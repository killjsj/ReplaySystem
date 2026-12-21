using System;

namespace ReplaySystem
{
    public sealed class Timeline
    {
        public int Start { get; }
        public int End { get; }
        public double Position { get; private set; }
        internal int LastSeek { get; private set; }
        internal long Seeks { get; private set; }
        internal bool Wrapped { get; private set; }
        internal bool MultipleLoops { get; private set; }
        bool paused, finished, zeroSpeed;
        public bool Paused
        {
            get => paused;
            set { paused = value; finished = zeroSpeed = false; }
        }
        public bool Finished => finished;
        public bool Loop { get; set; }
        public double Speed { get; private set; } = 1;
        public bool Reverse => Speed < 0;
        bool AtLimit => Reverse ? Position <= Start : Position >= End;

        public Timeline(int start, int end, int duration)
        {
            if (start < 0 || end <= start || end > duration)
                throw new ArgumentException($"Expected 0 <= start < end <= {duration / 1000.0:F3}s");
            Start = start;
            End = end;
            Position = LastSeek = start;
        }

        public void Seek(int ms)
        {
            if (ms < Start || ms > End) throw new ArgumentOutOfRangeException(nameof(ms));
            LastSeek = ms;
            Position = ms;
            finished = false;
            Seeks++;
        }

        public void Resume()
        {
            if (AtLimit) Seek(Reverse ? End : Start);
            Paused = false;
        }

        public void SetSpeed(double value)
        {
            if (double.IsInfinity(value) || double.IsNaN(value))
                throw new ArgumentOutOfRangeException(nameof(value), "Speed must be finite");
            if (value == 0) { Paused = true; zeroSpeed = true; return; }
            if (zeroSpeed) Paused = false;
            bool changedDirection = Reverse != (value < 0);
            Speed = value;
            if (!changedDirection) return;
            // Reverse from an automatic stop immediately. Keep a manual pause.
            if (finished) Paused = false;
            if (!Paused && AtLimit) Seek(Reverse ? End : Start);
        }

        public void Advance(double milliseconds)
        {
            if (!(milliseconds >= 0) || double.IsInfinity(milliseconds))
                throw new ArgumentOutOfRangeException(nameof(milliseconds));
            Wrapped = MultipleLoops = false;
            if (Paused || milliseconds == 0) return;
            double magnitude = Math.Abs(Speed);
            double distance = milliseconds * magnitude;
            double remaining = Reverse ? Position - Start : End - Position;
            if (distance < remaining)
            {
                Position += Reverse ? -distance : distance;
                return;
            }
            if (!Loop)
            {
                Position = Reverse ? Start : End;
                paused = finished = true;
                return;
            }

            double span = End - Start;
            Wrapped = true;
            MultipleLoops = distance - remaining >= span;
            // Reduce the elapsed time first if the product exceeds Double.MaxValue.
            double overrun = double.IsInfinity(distance)
                ? ((milliseconds % (span / magnitude)) * magnitude + span - remaining) % span
                : (distance - remaining) % span;
            Position = Reverse ? End - overrun : Start + overrun;
        }
    }
}
