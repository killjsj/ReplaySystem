using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DrawableLine;
using HarmonyLib;
using LabApi.Loader.Features.Paths;
using Mirror;
using ReplaySystem;
using UnityEngine;
using VoiceChat;
using VoiceChat.Networking;

public sealed partial class ServerReplayTest
{
    sealed class Observer : NetworkConnectionToClient
    {
        public Observer() : base(8969) { isAuthenticated = isReady = true; }
        public int Lines, Markers, Other;
        public override void Send(ArraySegment<byte> packet, int channelId = 0)
        {
            ushort type = BitConverter.ToUInt16(packet.Array, packet.Offset);
            if (type == NetworkMessages.GetId<DrawableLineMessage>() && channelId == 0) Lines++;
            else if (type == NetworkMessages.GetId<Hitmarker.HitmarkerMessage>() && channelId == 1) Markers++;
            else Other++;
        }
    }

    static Observer observer;
    [HarmonyPatch]
    static class WireProbe
    {
        [HarmonyTargetMethod]
        public static MethodBase Target() =>
            AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem.ForwardTrack"), "Tick");

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (observer != null) NetworkServer.connections.Add(observer.connectionId, observer);
        }

        [HarmonyFinalizer]
        public static void Finalizer()
        {
            if (observer != null) NetworkServer.connections.Remove(observer.connectionId);
        }
    }

    static void SendProbes()
    {
        var a = new NetworkConnectionToClient(9001);
        var b = new NetworkConnectionToClient(9002) { isAuthenticated = true, isReady = true };
        NetworkServer.connections.Add(a.connectionId, a);
        NetworkServer.connections.Add(b.connectionId, b);
        try
        {
            using var payload = NetworkWriterPool.Get();
            NetworkMessages.Pack(new NetworkPingMessage(42), payload);
            var batch = new Batcher(1200);
            batch.AddMessage(payload.ToArraySegment(), NetworkTime.localTime);
            batch.AddMessage(payload.ToArraySegment(), NetworkTime.localTime);
            using var wire = NetworkWriterPool.Get();
            if (!batch.GetBatch(wire)) throw new Exception("No ping batch");
            AccessTools.Method(typeof(NetworkServer), "OnTransportData").Invoke(null,
                new object[] { a.connectionId, wire.ToArraySegment(), 1 });
            a.isAuthenticated = a.isReady = true;
            a.Send(new DrawableLineMessage(2f, Color.yellow, new[] { Vector3.one, Vector3.up }), 0);
            a.Send(new Hints.HintMessage(new Hints.TextHint("ignore")));
            b.Send(new DisplayKit.Messages.CanvasVisibilityMessage { Id = 123, IsVisible = true });
            if (!ReferenceHub.TryGetHostHub(out var host)) throw new Exception("No host");
            a.Send(new VoiceMessage(host, VoiceChatChannel.Proximity, new byte[] { 1, 2 }, 2, false));
            NetworkServer.SendToReady(new Hitmarker.HitmarkerMessage(22), 1);
            NetworkServer.SendToReady(new Hitmarker.HitmarkerMessage(22), 1);
        }
        finally
        {
            NetworkServer.connections.Remove(a.connectionId);
            NetworkServer.connections.Remove(b.connectionId);
        }
        var next = new NetworkConnectionToClient(9001) { isAuthenticated = true, isReady = true };
        next.Send(new DrawableLineMessage(1f, Color.red, new[] { Vector3.up, Vector3.zero }));
    }

    int wireSession;
    void VerifyPackets()
    {
        string path = Path.Combine(PathManager.Configs.FullName, "ReplaySystem", "Replays", label + ".npr");
        using var reader = new Recorder.Player(path);
        var messages = new List<Recorder.Entry>();
        reader.ReadTimeline(TimeSpan.MaxValue, messages.Add);
        foreach (var p in messages) Log($"#{p.Sequence} {p.Time} in={p.Incoming} {p.ConnectionId}/{p.Session} ch={p.Channel} {p.MessageType}");
        var packets = messages.Where(p => p.ConnectionId == 9001 || p.ConnectionId == 9002).ToList();
        if (reader.Version != 3 || !reader.StartedUtc.HasValue || packets.Count != 11 ||
            packets.Count(p => p.Incoming && p.MessageType == typeof(NetworkPingMessage).FullName) != 2 ||
            packets.Count(p => !p.Incoming && p.MessageType == typeof(NetworkPongMessage).FullName) != 2 ||
            packets.Count(p => p.MessageType == typeof(Hitmarker.HitmarkerMessage).FullName) != 4 ||
            packets.Count(p => p.MessageType == typeof(VoiceMessage).FullName) != 1 ||
            packets.Count(p => p.MessageType == typeof(DrawableLineMessage).FullName) != 2 ||
            packets.Select(p => p.Session).Distinct().Count() != 3)
            throw new Exception("Unexpected NPR3 records");
        wireSession = packets.First().Session;
    }

    object SelectForward(string messages, int? session)
    {
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var track = AccessTools.Field(playback.GetType(), "Forward").GetValue(playback);
        return AccessTools.Method(track.GetType(), "Select").Invoke(track, new object[] { observer, messages, session });
    }

    void WireTest(float elapsed)
    {
        switch (phase)
        {
            case 0:
                LabApi.Features.Wrappers.Round.IsLobbyLocked = true;
                Run("record " + label);
                Next(1);
                break;
            case 1 when elapsed > .6f:
                SendProbes();
                Next(2);
                break;
            case 2 when elapsed > .8f:
                Run("stop");
                VerifyPackets();
                Run("play " + label + " 0");
                observer = new Observer();
                Run("forward list");
                try
                {
                    SelectForward("NetworkPingMessage", null);
                    throw new Exception("Allowed inbound command");
                }
                catch (TargetInvocationException e) when (e.InnerException is ArgumentException) { }
                SelectForward("HitmarkerMessage", null);
                SelectForward("off", null);
                Log(SelectForward("DrawableLineMessage", wireSession).ToString());
                Next(3);
                break;
            case 3 when elapsed > .4f:
                if (!Run("peers").Contains("conn=9001")) throw new Exception("Missing sessions");
                Run("resume");
                Next(4);
                break;
            case 4 when elapsed > 1.75f:
                if (observer.Lines != 1 || observer.Other != 0 || observer.Markers != 0) throw new Exception("Session filter failed");
                Run("play " + label + " 0");
                SelectForward(NetworkMessages.GetId<Hitmarker.HitmarkerMessage>().ToString(), null);
                Next(5);
                break;
            case 5 when elapsed > .35f:
                Run("resume");
                Next(6);
                break;
            case 6 when elapsed > 1.75f:
                if (observer.Lines != 1 || observer.Markers != 2 || observer.Other != 0) throw new Exception("Broadcast de-duplication failed");
                Log("PASS wire " + label);
                Disable();
                Application.Quit();
                break;
        }
    }
}
