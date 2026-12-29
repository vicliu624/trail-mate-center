using System.Text;
using System.Security.Cryptography;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class ManagedChatTests
{
    [Theory]
    [InlineData("retained")]
    [InlineData("missing")]
    [InlineData("different-store")]
    [InlineData("corrupt-hash")]
    public async Task LostReply_OnlyLooksUpOriginalOperation(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = RandomNumberGenerator.GetBytes(16);
            byte[]? owner = null, id = null;
            int sends = 0, queries = 0;
            const string message = "USB 收发测试";
            Task<byte[]> Exchange(byte[] frame, CancellationToken token)
            {
                var current = frame[4..20];
                var op = frame[38];
                frame[38] = 0;
                var request = Assert.IsType<object?[]>(ManagementWire.DecodeReply(frame));
                object?[] reply;
                switch (op)
                {
                    case 0:
                        reply = [1, 512, 320, 1, new object[] { 0, 112, 113, 114 }, 7];
                        break;
                    case 112:
                        reply = [1, store, new byte[16], 1, 256, 16, 15, null];
                        break;
                    case 113:
                        sends++;
                        owner = current;
                        id = (byte[])request[1]!;
                        Assert.Equal(message, request[3]);
                        Assert.Equal(new byte[] { 1, 2, 3, 4 }, (byte[])((object[])request[2]!)[3]);
                        var journal = Directory.GetFiles(directory.FullName, "*.json", SearchOption.AllDirectories).Single();
                        Assert.Contains(Convert.ToHexString(id), File.ReadAllText(journal));
                        Assert.DoesNotContain(message, File.ReadAllText(journal));
                        throw new TimeoutException();
                    case 114:
                        queries++;
                        Assert.False(current.SequenceEqual(owner!));
                        Assert.Equal(owner, (byte[])request[1]!);
                        Assert.Equal(id, (byte[])request[2]!);
                        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(message));
                        if (scenario == "corrupt-hash") hash[0] ^= 1;
                        reply = scenario == "missing" ? [1, null] :
                            [0, new object?[] { id, owner, hash, 1, null, 3, 4, 0 }];
                        break;
                    default: throw new InvalidOperationException();
                }
                return Task.FromResult(ManagementWire.Encode(1, current, frame[22..38], 0, reply));
            }
            var chat = new ManagedChat(new ManagementSession(Exchange, default), directory.FullName);
            Assert.Empty(await chat.LoadAsync(default));
            await Assert.ThrowsAsync<ArgumentException>(() => chat.SendAsync(1, 0, "00000000", message, default));
            await Assert.ThrowsAsync<TimeoutException>(() => chat.SendAsync(1, 0, "01020304", message, default));
            var afterRestart = new ManagedChat(new ManagementSession(Exchange, default), directory.FullName);
            var saved = Assert.Single(await afterRestart.LoadAsync(default));
            if (scenario == "different-store") store[0] ^= 1;
            var recovery = afterRestart.RecoverAsync(saved, default);
            if (scenario is "different-store" or "corrupt-hash")
                await Assert.ThrowsAsync<InvalidDataException>(() => recovery);
            else if (scenario == "missing") Assert.Null(await recovery);
            else Assert.Equal(Delivery.Delivered, (await recovery)!.Receipt!.Delivery);
            Assert.Equal(1, sends);
            Assert.Equal(scenario == "different-store" ? 0 : 1, queries);
        }
        finally { directory.Delete(true); }
    }
}
