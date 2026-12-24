using System;
using DisplayKit.Elements;
using UnityEngine;
using UnityEngine.UIElements;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        static ActionBatch delayed;
        static double dueAt;
        static DisplayCanvas countdown;
        static DisplayText countdownText;
        static int lastSecond;

        static string DelayStatus() => delayed == null ? "" :
            $"Starting in {Math.Max(0, dueAt - RunningTime.Elapsed.TotalSeconds):F2}s: {delayed.Description}";

        static void BeginDelay(ActionBatch batch, double seconds)
        {
            delayed = batch;
            dueAt = RunningTime.Elapsed.TotalSeconds + seconds;
            try
            {
                countdown = DisplayCanvas.Create();
                countdown.SortOrder = 1000;
                countdown.Position.Position = Position.Absolute;
                countdown.Position.Left = countdown.Position.Top = 0f;
                countdown.Size.Width = countdown.Size.Height = Length.Percent(100f);
                countdown.Align.AlignItems = Align.Center;
                countdown.Align.JustifyContent = Justify.Center;
                countdownText = countdown.AddText();
                countdownText.Text.Align = TextAnchor.MiddleCenter;
                countdownText.Text.FontSize = 52f;
                countdownText.Text.Color = Color.white;
                lastSecond = 0;
                ShowSeconds(seconds);
                countdown.Spawn();
            }
            catch { HideCountdown(); throw; }
        }

        static void ShowSeconds(double remaining)
        {
            int seconds = (int)Math.Ceiling(remaining);
            if (lastSecond == seconds) return;
            lastSecond = seconds;
            string verb = delayed.Output == null ? "播放" : delayed.Inputs.Count == 0 ? "录制" : "播放与录制";
            countdownText.Content = $"{seconds} 秒后开始{verb}";
        }

        static void HideCountdown()
        {
            delayed = null;
            try { countdown?.Destroy(); }
            catch (Exception error) { Logger.Error("Replay countdown: " + error); }
            countdown = null;
            countdownText = null;
        }

        internal static bool CancelDelay()
        {
            if (delayed == null) return false;
            var batch = delayed;
            HideCountdown();
            batch.Dispose();
            return true;
        }

        static void TickDelay()
        {
            if (delayed == null) return;
            try
            {
                double left = dueAt - RunningTime.Elapsed.TotalSeconds;
                if (left > 0) { ShowSeconds(left); return; }
                using var batch = delayed;
                HideCountdown();
                Logger.Info("Delayed replay: " + batch.Start());
            }
            catch (Exception error)
            {
                CancelDelay();
                Logger.Error("Delayed replay failed: " + error);
            }
        }
    }
}
