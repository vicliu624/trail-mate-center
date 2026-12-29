using TrailMateCenter.Models;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

// Only HELLO and the management operations used by the selected bundled page.
// No general serial writer, incoming event feed, identity archive or bootloader.
public sealed class WorkspaceProtocol
{
    private readonly ManagementSession _session;
    private readonly DeviceInfo _info;
    private readonly string _tool;
    private bool _hello;

    public WorkspaceProtocol(string tool, ManagementSession session, DeviceInfo info)
    {
        if (tool is not ("device" or "tracks" or "geocaching")) throw new ArgumentException(nameof(tool));
        _session = session;
        _info = info;
        _tool = tool;
    }

    public CancellationToken Lifetime => _session.Lifetime;

    private static bool Allowed(string tool, int op) => op is >= 0 and <= 3 || tool switch
    {
        "device" => op is >= 16 and <= 23 or >= 32 and <= 36,
        "tracks" => op is >= 32 and <= 38 or >= 48 and <= 50 or >= 80 and <= 101,
        "geocaching" => op is >= 32 and <= 38 or >= 48 and <= 50 or >= 64 and <= 77,
        _ => false
    };

    internal static int CheckRequest(string tool, byte[] payload, byte[] nativeOwner, ManagementCapabilities caps)
    {
        if (payload.Length is < 40 or > 512 || payload.Length > caps.FrameBytes ||
            payload[0] != 0x95 || payload[1] != 1 || payload[2] != 0xc4 || payload[3] != 16 ||
            payload[20] != 0xc4 || payload[21] != 16 || payload.AsSpan(4, 16).SequenceEqual(nativeOwner) ||
            payload[38] >= 128 || !Allowed(tool, payload[38]) || !caps.Operations.Contains(payload[38]))
            throw new InvalidDataException("Operation unavailable in shared workspace");
        var body = ManagementWire.DecodeDocument(payload[39..]) as object?[] ?? throw new InvalidDataException();
        if (payload[38] == 0 && body.Length != 0) throw new InvalidDataException();
        if (payload[38] is 32 or 37 or 38)
        {
            int index = payload[38] == 38 ? 0 : 1;
            if (body.Length <= index || body[index] is not int kind || !(tool switch
            {
                "device" => kind == 1,
                "tracks" => kind is 3 or 4 or 7 or 8 or 9 or 10 or 11,
                "geocaching" => kind is 2 or 5 or 6,
                _ => false
            })) throw new InvalidDataException("Transfer type");
        }
        return payload[38];
    }

    internal static byte[] Capabilities(string tool, byte[] payload, ManagementCapabilities caps) =>
        ManagementWire.Encode(1, payload[4..20], payload[22..38], 0,
            new object[] { 1, caps.FrameBytes, caps.ChunkBytes, caps.Window,
                caps.Operations.Where(op => Allowed(tool, op)).Cast<object>().ToArray(), caps.Schema });

    public async Task<byte[]> RespondAsync(byte[] bytes, CancellationToken token)
    {
        Lifetime.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 10 or > 522) throw new InvalidDataException("Frame length");
        var codec = new HostLinkCodec();
        codec.Append(bytes);
        var frame = codec.DrainFrames().Single();
        if (frame.Payload.Length + HostLinkConstants.MinFrameSize != bytes.Length)
            throw new InvalidDataException("Frame boundary");
        if (frame.Type == HostLinkFrameType.Hello && frame.Payload.IsEmpty)
        {
            var writer = new HostLinkBufferWriter();
            writer.WriteUInt16(_info.ProtocolVersion);
            writer.WriteUInt16(_info.Capabilities.MaxFrameLength);
            writer.WriteUInt32((uint)_info.Capabilities.CapabilitiesMask);
            writer.WriteString8(_info.Model);
            writer.WriteString8(_info.FirmwareVersion);
            _hello = true;
            return HostLinkCodec.Encode(new(HostLinkFrameType.HelloAck, frame.Seq, writer.ToArray()));
        }
        if (_hello && frame.Type == HostLinkFrameType.ManagementRequest)
        {
            try
            {
                var response = await _session.ExchangeWorkspaceAsync(_tool, frame.Payload.ToArray(), token);
                return HostLinkCodec.Encode(new(HostLinkFrameType.ManagementResponse, frame.Seq, response));
            }
            catch (InvalidDataException) { }
        }
        return HostLinkCodec.Encode(new(HostLinkFrameType.Ack, frame.Seq, new byte[] { (byte)HostLinkErrorCode.Unsupported }));
    }
}
