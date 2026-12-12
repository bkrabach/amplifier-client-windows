# Amplifier for Windows

Amplifier's native workspace for Windows 11, with a tray menu and optional Tempo.
Open one or more computers in separate windows, each with its own sign-in. The
workspace uses the web client served by that computer; it contains no second
agent runtime.

This is an **unsigned development preview**. Signed installation and physical Windows acceptance are still required before
consumer release.

## Try the workspace

Open `Amplifier.exe`, add the computer's Amplifier address, then sign in normally.
Use **Computers** to switch within the same window; each computer keeps its page
and draft. **Amplifier → New window** opens a separate window. Closing a
window leaves the app running; use **Quit Amplifier** to exit.

If Amplifier is already installed locally, choose **Settings → Computers → Use this
computer** once. The app then starts that service when needed and asks before stopping it
on Quit. Remote computers keep running. Existing sign-in startup preferences stay
with the installed service.

Tempo starts hidden for new users. Enable its connection from **Settings → Computers
→ Connection options → Connect Tempo**, then choose **Show Tempo** in the tray menu. Existing
preferences and saved replies are retained.

## Design and development

- [Product direction](https://github.com/microsoft/amplifier/tree/main/docs/product)
- [Windows vision](docs/VISION.md) and [contract](contracts/windows-client.v1.md)
- [Architecture](docs/architecture.md)
- [Contributing](CONTRIBUTING.md) and [qualification](docs/qualification.md)

The source home is `bkrabach/amplifier-client-windows`. This client does not copy
browser profiles or turn chat pairing into computer-control permission. Keep
credentials, private addresses and screenshots out of public source.

## Contributing

> [!NOTE]
> This project is not currently accepting external contributions, but we're actively working toward opening this up. We value community input and look forward to collaborating in the future. For now, feel free to fork and experiment!

Most contributions require you to agree to a
Contributor License Agreement (CLA) declaring that you have the right to, and actually do, grant us
the rights to use your contribution. For details, visit [Contributor License Agreements](https://cla.opensource.microsoft.com).

When you submit a pull request, a CLA bot will automatically determine whether you need to provide
a CLA and decorate the PR appropriately (e.g., status check, comment). Simply follow the instructions
provided by the bot. You will only need to do this once across all repos using our CLA.

This project has adopted the [Microsoft Open Source Code of Conduct](https://opensource.microsoft.com/codeofconduct/).
For more information see the [Code of Conduct FAQ](https://opensource.microsoft.com/codeofconduct/faq/) or
contact [opencode@microsoft.com](mailto:opencode@microsoft.com) with any additional questions or comments.

## Trademarks

This project may contain trademarks or logos for projects, products, or services. Authorized use of Microsoft
trademarks or logos is subject to and must follow
[Microsoft's Trademark & Brand Guidelines](https://www.microsoft.com/legal/intellectualproperty/trademarks/usage/general).
Use of Microsoft trademarks or logos in modified versions of this project must not cause confusion or imply Microsoft sponsorship.
Any use of third-party trademarks or logos are subject to those third-party's policies.
