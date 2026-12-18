# J1939 interoperability on Linux

This executable tests CanKit.Pro.J1939 and its J1939Tp transport against the
[Linux J1939 stack](https://docs.kernel.org/networking/j1939.html) on one isolated
`vcan` interface. CanKit.Pro uses the SocketCAN adapter in Classic CAN mode.
[can-utils](https://github.com/linux-can/can-utils) provides the Linux peer
(`j1939acd`, `j1939cat`) and an independent raw capture (`candump -L`).

## Run

Use a Linux host or VM with the SDK selected by [global.json](../../global.json)
and the .NET 10 runtime. A container shares its host's kernel. The host needs
`CONFIG_CAN_RAW`, `CONFIG_CAN_VCAN` and `CONFIG_CAN_J1939`, built in or available
as modules. On Debian, install the tools and create a fresh interface. Only
installation and interface setup require privileges.

```sh
sudo apt-get install can-utils iproute2 libsocketcan-dev
sudo modprobe vcan
sudo modprobe can-raw
sudo modprobe can-j1939
sudo ip link add dev vcan670 type vcan
sudo ip link set dev vcan670 up
```

Skip the corresponding `modprobe` for built-in drivers. Run from the repository
root with no other traffic or address claim daemons on this interface.

```sh
uname -r
dpkg-query -W can-utils
dotnet run -c Release --project tools/CanKit.Pro.J1939Interop -- vcan670
```

The optional argument defaults to `vcan0`. The runner checks the link type
and requires an up `vcan` device. It leaves the interface in place. After the
run, remove the interface you created with `sudo ip link del dev vcan670`.

The solution builds this tool on all platforms. Run it explicitly, separately
from `dotnet test`. Only exit code 0 means every check passed. Missing Linux
J1939 support, a missing tool, a timeout or a mismatch returns nonzero. If
`j1939acd` reports `socket(j1939): Protocol not supported`, check the running
kernel and load `can-j1939` on the host.

## What to look for

The runner prints the path under `artifacts/j1939-interop/`. Each contest
has a timestamped raw frame log in that directory, also retained on failure.
The first log includes discovery and transport. The two binary files hold
the exact request and transport payload supplied to `j1939cat`.

Both participants prefer `0x80`. Linux claims it first so that the test
observes a collision. The lower NAME is `81122334455667F0`, the higher
`8212233445566701`. Both appear least-significant byte first in the trace.

| Trace | Lower NAME | Expected outcome |
| --- | --- | --- |
| `cankit-wins.log` | CanKit.Pro | CanKit.Pro holds 0x80, Linux moves to 0x81 |
| `linux-wins.log` | Linux | Linux defends 0x80, CanKit.Pro moves to 0x81 |
| `cannot-claim.log` | Linux | Linux keeps 0x80, CanKit.Pro has fallback disabled and sends Cannot Claim from 0xFE |

- **Discovery** uses a global Request (PGN 59904, bytes `00 EE 00`) in both
  directions and checks the source address and all eight NAME bytes in
  Address Claimed (PGN 60928). The node consumes claims internally. A
  subscription on its shared CanKit.Pro.RawCan service verifies reception
  of the Linux reply alongside the trace.
- **Transport** sends `00112233445566778899AABBCCDDEEFF10203040` in each
  direction for both BAM (PGN `0xFF42`) and addressed RTS/CTS (PGN `0xEF00`).
  Both receivers must reproduce all 20 bytes. The trace must show the
  announcement and three numbered TP.DTs, with a CTS before the data and
  EndOfMsgAck after it for addressed transfers. The checks include direction,
  size, PGN, data and padding. Priority may differ between the stacks.
  Single-frame `A1` probes wait for the Linux reader, `A2` marks its readiness
  and `A3` marks the end of a transfer.

## Run record and scope

Verified on Linux `6.12.117+deb13-arm64` (Debian), can-utils
`2023.03-1+b2`, libsocketcan `0.0.12-1+b2`, .NET runtime `10.0.12`
and CanKit.Adapter.SocketCAN `0.5.6`. The executable was built with SDK
`11.0.101` and run in an arm64 VM on `vcan0` without a physical adapter.

This covers Classic CAN interoperability. Physical timing, electrical
arbitration, J1939-22 (CAN FD) and SAE J1939/82 conformance are outside its
scope. If the stacks disagree, preserve the trace and check the applicable
SAE revision before assigning a fault.
