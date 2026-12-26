using System.Threading.Tasks;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Sdo;
using Xunit;
using static CanKit.Pro.Tests.TestCases.CANopen.Conformance.SdoReplay;

namespace CanKit.Pro.Tests.TestCases.CANopen.Conformance;

// FR-CO-003/004. Both roles share one actor and a 100 ms inactivity limit.
// Progress at 60 ms extends only the indicated session to 160 ms.
public class Cia301TimeoutReplayTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Only_The_Idle_Session_Expires(bool block, bool idleClient)
    {
        using var r = new SdoReplay();
        var od = r.Node.ObjectDictionary;
        od.AddDomain(0x2235, 3, Bytes("ABCD"));
        var get = r.Node.SdoUploadAsync(0x11, 0x2001, 2, block ? SdoTransferMode.Block : SdoTransferMode.Auto);
        await r.ExpectAsync("upload", Client, block ? "A401200203000000" : "4001200200000000");
        if (block)
        {
            await r.FromServerAsync("C601200208000000", "A300000000000000");
            await r.FromClientAsync("C635220308000000", "A435220303000000");
        }
        else
        {
            await r.FromServerAsync("4101200208000000", "6000000000000000");
            await r.FromClientAsync("2135220308000000", "6035220300000000");
        }

        await r.AdvanceAsync(60);
        if (idleClient)
        {
            if (block) await r.FromClientAsync("0101020304050607");
            else await r.FromClientAsync("0001020304050607", "2000000000000000");
        }
        else
        {
            if (block) await r.FromServerAsync("0101020304050607");
            else await r.FromServerAsync("0001020304050607", "7000000000000000");
        }
        await r.AdvanceAsync(39);
        get.IsCompleted.Should().BeFalse();
        od.ReadRaw(0x2235, 3).Should().Equal(Bytes("ABCD"));

        if (idleClient)
        {
            await r.AdvanceAsync(1, Client, "8001200200000405");
            await AbortedAsync(get, 0x05040000);
            if (block)
            {
                await r.FromClientAsync("8208000000000000", "A202030000000000");
                await r.FromClientAsync("D9AC760000000000", "A100000000000000");
            }
            else await r.FromClientAsync("1D08000000000000", "3000000000000000");
            od.ReadRaw(0x2235, 3).Should().Equal(Bytes("0102030405060708"));

            var retry = r.Node.SdoUploadAsync(0x11, 0x2001, 2);
            await r.ExpectAsync("retry", Client, "4001200200000000");
            await r.FromServerAsync("4B012002CAFE0000");
            (await retry.WithTimeoutAsync(Guard)).Should().Equal(Bytes("CAFE"));
        }
        else
        {
            await r.AdvanceAsync(1, Server, "8035220300000405");
            od.ReadRaw(0x2235, 3).Should().Equal(Bytes("ABCD"));
            get.IsCompleted.Should().BeFalse();
            if (block)
            {
                await r.FromServerAsync("8208000000000000", "A202030000000000");
                await r.FromServerAsync("D9AC760000000000", "A100000000000000");
            }
            else await r.FromServerAsync("1D08000000000000");
            (await get.WithTimeoutAsync(Guard)).Should().Equal(Bytes("0102030405060708"));
            await r.FromClientAsync("2B352203CAFE0000", "6035220300000000");
            od.ReadRaw(0x2235, 3).Should().Equal(Bytes("CAFE"));
        }
        await r.AdvanceAsync(101); // no orphaned deadline
    }
}
