# Telegram Panel

[English](README.md) | [中文](README.zh-CN.md)

<img src="./docs/images/telegram-panel-banner.jpg" alt="Telegram Panel multi-account operations" width="100%" />

A multi-account Telegram management panel built with **WTelegramClient**, a **.NET 8**
backend, and a **Vue 3** management UI.

<p align="center">
  <a href="https://t.me/zhanzhangck"><img src="https://img.shields.io/badge/Telegram-站长仓库-blue?logo=telegram" alt="Telegram 站长仓库"></a>
  <a href="https://t.me/vpsbbq"><img src="https://img.shields.io/badge/Telegram-NexHub_AI社区-blue?logo=telegram" alt="Telegram NexHub AI社区"></a>
</p>

> **Prefer the command line?** Try [telegram-agentcli](https://github.com/moeacgx/telegram-agentcli/),
> a standalone Telegram CLI. After signing in, run `tg chats -u` to list unread chats.
> You can also connect an AI agent via MCP or a Skill to manage multiple accounts.

## ✨ Current capabilities

- 📥 **Account onboarding:** Telethon, TData, and StringSession import; Telethon and TData
  export; phone-code, QR-code, and 2FA login.
- 🌐 **Account-bound proxies:** HTTP, SOCKS5, MTProxy,
  [Resin](https://github.com/Resinat/Resin) sticky routes, and managed Cloudflare WARP,
  with per-account and batch binding, categories, used/unused filters, and egress IP,
  location, city, and ISP checks.
- 🔒 **Safe first connection:** import and login select and freeze the route before the first
  Telegram request instead of connecting directly and changing IP afterward.
- 🛡️ **Account maintenance:** status checks, transient-connection recovery, safe invalid-account
  cleanup, device logout, 2FA, and recovery-email management.
- 👥 **Channels, groups, and bots:** creation, sync, categories, invitations, admin changes,
  public conversion, leave/disband operations, and link export.
- 🤖 **Automation:** immediate and scheduled tasks, pause/edit/rerun controls, data dictionaries,
  templates, and optional OpenAI-compatible verification assistance.
- 🧩 **Modules and APIs:** installable `.tpm` or `.zip` extensions for tasks, APIs, and management
  pages, with legacy Razor page compatibility.

## Sponsors

<p align="center">
  <a href="https://www.ipwo.net/?ref=githubTelegramPanel"><img src="docs/images/ipwo-banner.png" alt="IPWO 住宅代理" width="640" /></a>
</p>

[IPWO 住宅代理](https://www.ipwo.net/?ref=githubTelegramPanel)提供动态住宅代理、静态住宅代理及无限住宅代理，拥有 195+ 地区住宅 IP 资源。支持 HTTP(S)、SOCKS5 协议及国家、城市级定位，满足 AI 开发、数据采集和跨境业务中的不同网络需求。静态住宅代理低至 9.9 元/月/条，动态住宅代理支持 2GB 免费测试。

- 🎁 专属优惠码：`0200`
- 🔗 官方入口：[立即访问 IPWO 官网](https://www.ipwo.net/?ref=githubTelegramPanel)

## 🐳 Install with Docker

Requirements: Docker Engine, or Docker Desktop with WSL2 on Windows.

```bash
git clone https://github.com/moeacgx/Telegram-Panel
cd Telegram-Panel
cp .env.example .env
docker compose pull
docker compose up -d
```

Open <http://localhost:5000> and sign in with the initial credentials:

- Username: `tgpanel`
- Password: read `admin-bootstrap-password.txt` in the private persistent credentials directory (Docker: `docker-data`). From v1.31.87, a random initial password replaces the shared default. Change it after signing in; existing credentials remain valid, but old browser sessions must sign in again.

Change the initial password after the first sign-in. Persistent data is stored in
`./docker-data`; back up that directory before updates or migrations.

Proxy, WARP, and Resin setup details live in
[Proxy management and account egress](docs/guides/proxy-management.md) and
[Account import](docs/guides/account-import.md), not in this README.

## Download and update

- Docker image: `ghcr.io/moeacgx/telegram-panel:latest`
- Windows installer and Linux packages:
  [latest GitHub Release](https://github.com/moeacgx/Telegram-Panel/releases/latest)
- In-app Docker update: **version badge → Version info → Check for updates → Update and restart**

Check the [update guide](docs/getting-started/update.md) before changing an existing deployment.

## Develop locally

Install the .NET 8 SDK and use the repository-pinned pnpm version:

```bash
corepack enable
pnpm --dir frontend install --frozen-lockfile
pnpm --dir frontend run build
dotnet run --project src/TelegramPanel.Web
```

Open <http://localhost:5000>.

## Documentation

- [Installation](docs/getting-started/installation.md)
- [Account import](docs/guides/account-import.md)
- [Proxy management and account egress](docs/guides/proxy-management.md)
- [Configuration and persistent data](docs/reference/configuration.md)
- [Module development](docs/developer/modules.md)
- [API reference](docs/reference/api.md)
- [Documentation site](https://moeacgx.github.io/Telegram-Panel/)

## Screenshots

More screenshots: `screenshot/`

| | | |
|---|---|---|
| <img src="screenshot/Dashboard.png" width="300" /> | <img src="screenshot/account.png" width="300" /> | <img src="screenshot/Import account.png" width="300" /> |

## Star History

[![Star History Chart](https://star-history.dera.page/svg?repos=moeacgx/Telegram-Panel&type=Date)](https://star-history.dera.page/#moeacgx/Telegram-Panel&Date)
