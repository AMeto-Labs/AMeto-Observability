**A build for demo servers, not a release.** It is the release branch as it was, before the full test run. Servers are
not offered it as an update, and a server that runs it is offered none: move it to the next build or to the release by hand.

### Docker

```bash
docker pull ghcr.io/ameto-labs/ameto:__VERSION__   # or the moving tag :rc, the newest demo build
```

### Linux (systemd)

```bash
mkdir ameto && tar -xzf ameto-__VERSION__-linux-x64.tar.gz -C ameto && cd ameto
sudo ./install.sh --binary ./Ameto.Server
```

---
