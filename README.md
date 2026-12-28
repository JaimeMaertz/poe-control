# poe-control

A desktop app for restarting PoE devices and switching their power off and on, without walking to the rack or logging in to the switch. It finds the managed switches on your network, reads every PoE port, and shows a device list and a diagram. Each port shows what it's drawing, and has a button to restart its device.

![poe-control with two switches, an Extron and a Sennheiser receiver drawing power, and the link between the switches](docs/screenshot.png)

- **Every PoE port on one row:** the switch and port, the device on it (named from [pinger](https://github.com/JaimeMaertz/pinger)'s device database), its IP, the power it draws in watts, its PoE class and status. Search and filter by name, IP, MAC, maker or port.
- **Restart**, **Off** and **On** on each row. Each asks you to confirm, naming the device, port and switch. You get an extra warning when the port is this PC's own, a link to another switch, a Wi-Fi access point, or carries several devices.
  - A restart is watched: the switch is read again until the port draws power with the device seen on it.
- **Off isn't saved** until you press **Save to startup** on the switch's card. Until then the card warns which ports aren't saved, and a restart of the switch turns them back on.
- **The diagram** is [net-diagram](https://github.com/JaimeMaertz/net-diagram)'s drawing of the switches and the devices on each port, with each port's PoE draw. **Ctrl + mouse wheel** zooms toward the pointer, and dragging moves it.
- **An activity list** of every action and its result.
- Windows. C# on .NET 10 with [Avalonia](https://avaloniaui.net/), plus a Go core that talks to the switches.

## Switches

| Switch                                   | Restart                | Off / On                                   |
| ---------------------------------------- | ---------------------- | ------------------------------------------ |
| NETGEAR M4250 / M4350                    | `poe reset`            | `no poe` / `poe`                           |
| Cisco Catalyst 1300 / CBS350             | off, 3 s, on           | `power inline never` / `power inline auto` |
| TP-Link JetStream (TL-SG3428XMP and kin) | shown, not changed yet |                                            |

The NETGEAR commands have been run on a real M4250. The Cisco ones come from Cisco's CLI guide and haven't been tried on a switch yet, and the confirm says so: try them on a port you can afford to lose first. TP-Link switches are read and shown; their buttons stay off until a TP-Link session for changes is written.

## Install

Download `poe-control.exe` and `poe-control-core.exe` from the [Releases](https://github.com/JaimeMaertz/poe-control/releases) page and keep them in the same folder. `poe-control.exe` is self-contained: no .NET install needed.

It needs **pinger** too: put `pinger.exe` on PATH, or in the same folder. The scan runs it, and device names come from the `devices.json` beside it.

The exe isn't code-signed, so Windows SmartScreen may warn on first run: choose **More info**, then **Run anyway**.

## Using it

1. **Scan.** The subnets default to this PC's adapters' subnets; add others by hand. The switches found are listed, ticked when a login is saved for them.
2. **Set login…** saves a switch's login in Windows Credential Manager, under the same name net-diagram uses (`net-diagram:<switch MAC>`). A switch logged into in either tool works in both, and the password is never written to a file.
3. **Read switches** reads the ticked ones: the device list, the diagram, and a card per switch.
4. **Restart / Off / On** on a row. Before changing anything, the app checks that the switch at that address is still the one it read (by its MAC), and refuses if not. It stops, and says what the switch answered, on any reply it doesn't recognize.
5. **Save to startup** on a switch's card writes the switch's whole running configuration to startup. That keeps your PoE changes through a restart of the switch, along with any other change made on it since its last save. The confirm says so.

**"Power back" is the switch's view:** the port draws power and the device's MAC is seen on it again. The device itself may still be booting.

The app reads each switch's running and startup configurations to find ports turned off and unsaved changes. They are searched for PoE lines only and never shown or saved.

## Build and test

```
dotnet run --project src/PoeControl.Tests                 # checks of what the window shows and asks
cd core && go test ./...                                  # the core: commands per switch, unsaved, reads, failures
cd core && go build -o poe-control-core.exe ./cmd/poe-control-core
dotnet build src/PoeControl.App                           # copy poe-control-core.exe beside the built exe, or keep the repo's layout
```

Publishing as one file:

```
dotnet publish src/PoeControl.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish/win-x64
cd core && go build -trimpath -ldflags "-s -w -X main.version=v1.0.0" -o ../publish/win-x64/poe-control-core.exe ./cmd/poe-control-core
```

`poe-control-core version` prints the version stamped there (`dev` without it).

## Source layout

- `core/`: the Go core. `poe.go` reads switches through net-diagram, sends the PoE commands, and works out off and unsaved ports from the configurations. `internal/switchcli/` is the switch session (net-diagram's, with configuration mode and save added). `cmd/poe-control-core/` is the command the app runs: one command per run, one JSON answer.
- `src/PoeControl.Core/`: runs the core and works out what the window shows and asks.
- `src/PoeControl.App/`: the window.
- `src/PoeControl.Tests/`: checks on `testdata/read-two-switches.json`, a read of net-diagram's two-switch sample.

## Related tools

- [net-diagram](https://github.com/JaimeMaertz/net-diagram): draws how switches and devices connect; poe-control reads switches through it
- [pinger](https://github.com/JaimeMaertz/pinger): the subnet sweep the scan runs, and the device database
- [net-watch](https://github.com/JaimeMaertz/net-watch): watches devices come and go on the network
- [ip-table-database-editor](https://github.com/JaimeMaertz/ip-table-database-editor): names devices into pinger's database

## License

Source-available: an MIT-based license with no-resale and no-bundling conditions (see
[LICENSE](LICENSE)), not an OSI open-source license. You're free to use it and modify it,
including at work and on paid jobs (installing it on a client's computers included), to share
it free of charge on its own, and to charge for installing, training on or supporting it. Keep
the copyright notice and the license with any copy.

What needs permission is selling it, selling a product or hosted service built on it, or
bundling it with a commercial product: shipping it in or alongside software, hardware or a
service that is sold, licensed or rented, even if this tool is included free. For that,
contact JaimeMaertz@gmail.com.

Contributions are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md).
