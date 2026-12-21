using Mirror;
using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace ReplaySystem
{
    public static class Messages
    {
        delegate void RecordMessage(Recorder recorder, int target, int channel, NetworkMessage message);
        static readonly ConcurrentDictionary<Type, RecordMessage> Writers = new();

        public static void Record(this Recorder recorder, int target, int channel, NetworkMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            Writers.GetOrAdd(message.GetType(), CreateWriter)(recorder, target, channel, message);
        }

        static RecordMessage CreateWriter(Type type)
        {
            if (!type.IsValueType) throw new ArgumentException("Mirror requires a struct message");
            var method = typeof(Messages).GetMethod(nameof(WriteBoxed), BindingFlags.Static | BindingFlags.NonPublic);
            return (RecordMessage)method.MakeGenericMethod(type).CreateDelegate(typeof(RecordMessage));
        }

        static void WriteBoxed<T>(Recorder recorder, int target, int channel, NetworkMessage message)
            where T : struct, NetworkMessage => recorder.Record<T>(target, channel, (T)message);

        public static void Record<T>(this Recorder recorder, int target, int channel, T message)
            where T : struct, NetworkMessage
        {
            using (var writer = NetworkWriterPool.Get())
            {
                NetworkMessages.Pack(message, writer);
                recorder.Record(target, channel, writer.ToArraySegment());
            }
        }

        // Mirror readers must be registered and the game context initialized.
        public static bool TryRead<T>(byte[] packet, out T message) where T : struct, NetworkMessage
        {
            using (var reader = NetworkReaderPool.Get(new ArraySegment<byte>(packet)))
            {
                if (NetworkMessages.UnpackId(reader, out var id) && id == NetworkMessages.GetId<T>())
                {
                    message = reader.Read<T>();
                    return true;
                }
                message = default;
                return false;
            }
        }
    }
}
