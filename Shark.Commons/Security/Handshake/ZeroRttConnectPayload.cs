using Shark.Data;
using System;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Shark.Security.Handshake
{
    /// <summary>
    /// Wire encoding for an initial TCP <c>CONNECT</c> request piggybacked inside a Shark v9 0-RTT handshake:
    /// <c>[streamId (4B LE) | UTF-8 JSON HostData]</c>.
    /// </summary>
    public static class ZeroRttConnectPayload
    {
        public static byte[] Encode(int streamId, HostData target)
        {
            if (streamId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(streamId), "Stream ID must be positive.");
            }

            ArgumentNullException.ThrowIfNull(target);
            target.Validate();

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(target);
            byte[] buffer = new byte[4 + jsonBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), streamId);
            jsonBytes.CopyTo(buffer.AsSpan(4));
            return buffer;
        }

        public static bool TryDecode(ReadOnlySpan<byte> payload, out int streamId, out HostData? target)
        {
            streamId = 0;
            target = null;

            if (payload.Length <= 4)
            {
                return false;
            }

            int parsedId = BinaryPrimitives.ReadInt32LittleEndian(payload[..4]);
            if (parsedId <= 0)
            {
                return false;
            }

            try
            {
                var host = JsonSerializer.Deserialize<HostData>(payload[4..]);
                if (host is null)
                {
                    return false;
                }

                host.Validate();
                streamId = parsedId;
                target = host;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
