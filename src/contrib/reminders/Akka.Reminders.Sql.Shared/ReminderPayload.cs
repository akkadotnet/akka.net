#nullable enable

namespace Akka.Reminders.Sql.Shared;

internal static class ReminderPayload
{
    internal static (int SerializerId, string? Manifest, byte[] Payload) Serialize(
        Akka.Serialization.Serialization serialization, object message)
    {
        var serializer = serialization.FindSerializerFor(message);
        var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
        return (serializer.Identifier, manifest, serializer.ToBinary(message));
    }

    internal static object Deserialize(Akka.Serialization.Serialization serialization, int serializerId,
        string? manifest, byte[] payload, in ReminderIdentity identity, DateTimeOffset? deliveryDeadlineUtc)
    {
        try
        {
            return serialization.Deserialize(payload, serializerId, manifest ?? string.Empty);
        }
        catch (Exception ex)
        {
            throw new UnreadablePayloadException(identity, deliveryDeadlineUtc, serializerId, manifest, ex);
        }
    }
}
