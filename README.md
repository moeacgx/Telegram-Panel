# Telegram Panel

[English](README.md) | [中文](README.zh-CN.md)

<img src="./docs/images/telegram-panel-banner.jpg" alt="Telegram Panel multi-account operations" width="100%" />

A multi-account Telegram management panel built with **WTelegramClient**, a **.NET 8**
backend, and a **Vue 3** management UI.

<p align="center">
  <a href="https://t.me/zhanzhangck"><img src="https://img.shields.io/badge/Telegram-站长仓库-blue?logo=telegram" alt="Telegram 站长仓库"></a>
  <a href="https://t.me/vpsbbq"><img src="https://img.shields.io/badge/Telegram-NexHub_AI社区-blue?logo=telegram" alt="Telegram NexHub AI社区"></a>
</p>

<p align="center">
  📚 <b><a href="https://moeacgx.github.io/Telegram-Panel/">Documentation</a></b> |
  🖼️ <b><a href="#screenshots">Screenshots</a></b>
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

These screenshots show Telegram Panel v1.32.0 running locally with demo data for a fictional travel magazine. Click any image to view it at full size.

[![Dashboard showing account health, channel count, network status and recent task progress](screenshot/Dashboard.png)](screenshot/Dashboard.png)

<table>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/account.png"><img src="screenshot/account.png" alt="Account categories, assigned proxies and status"><br>Accounts</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/proxies.png"><img src="screenshot/proxies.png" alt="Egress IPs, latency and usage for WARP and other proxies"><br>Proxies</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/channels.png"><img src="screenshot/channels.png" alt="Channels with categories, member counts and owners"><br>Channels</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/tasks.png"><img src="screenshot/tasks.png" alt="Scheduled tasks, active jobs and task history in dark mode"><br>Task center</a></td>
  </tr>
</table>

<details>
<summary><b>Account import, sign-in and security</b></summary>

<table>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/Import%20account.png"><img src="screenshot/Import%20account.png" alt="Proxy, category and device settings for a ZIP import" loading="lazy"><br>ZIP import</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/Login%20with%20mobile%20phone%20number.png"><img src="screenshot/Login%20with%20mobile%20phone%20number.png" alt="Phone sign-in with a dedicated WARP proxy" loading="lazy"><br>Phone sign-in</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/qr-login.png"><img src="screenshot/qr-login.png" alt="QR sign-in with automatic selection of an idle WARP proxy" loading="lazy"><br>QR code sign-in</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/account-details.png"><img src="screenshot/account-details.png" alt="Account notes, login email and saved device parameters" loading="lazy"><br>Account details</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/equipment.png"><img src="screenshot/equipment.png" alt="Desktop, Android and iOS sessions for one account" loading="lazy"><br>Active sessions</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/System%20notification.png"><img src="screenshot/System%20notification.png" alt="Sign-in alerts and account security notifications" loading="lazy"><br>Security alerts</a></td>
  </tr>
</table>

</details>

<details>
<summary><b>Device profiles, WARP and API settings</b></summary>

<table>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/api-platforms.png"><img src="screenshot/api-platforms.png" alt="Platform selector for a custom Telegram API entry" loading="lazy"><br>API platform</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/device-profiles.png"><img src="screenshot/device-profiles.png" alt="Built-in and custom device profiles matched to the registered API platform" loading="lazy"><br>Device profiles</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/warp-batch.png"><img src="screenshot/warp-batch.png" alt="Quantity and name fields for a batch of WARP proxies" loading="lazy"><br>Bulk WARP creation</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/api-center.png"><img src="screenshot/api-center.png" alt="Dark mode preview of the MCP configuration for Codex" loading="lazy"><br>MCP setup</a></td>
  </tr>
</table>

</details>

<details>
<summary><b>Channels, groups and bots</b></summary>

<table>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/Create%20channel.png"><img src="screenshot/Create%20channel.png" alt="Channel owner, category, name and description" loading="lazy"><br>Create a channel</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/groups.png"><img src="screenshot/groups.png" alt="Group categories, member counts and last sync times in dark mode" loading="lazy"><br>Groups</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/bots.png"><img src="screenshot/bots.png" alt="Bot setup and the number of chats managed by each bot" loading="lazy"><br>Bots</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/BOT%20management%20channel.png"><img src="screenshot/BOT%20management%20channel.png" alt="Channel status, linked bots and last sync times" loading="lazy"><br>Bot channels</a></td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top"><a href="screenshot/Invite%20users%20in%20batches.png"><img src="screenshot/Invite%20users%20in%20batches.png" alt="Invite members to selected channels with a saved list of usernames" loading="lazy"><br>Bulk invitations</a></td>
    <td width="50%" align="center" valign="top"><a href="screenshot/Set%20up%20administrators%20in%20batches.png"><img src="screenshot/Set%20up%20administrators%20in%20batches.png" alt="Admin titles and permissions for multiple channels" loading="lazy"><br>Admin permissions</a></td>
  </tr>
</table>

</details>

## Star History

[![Star History Chart](https://star-history.dera.page/svg?repos=moeacgx/Telegram-Panel&type=Date)](https://star-history.dera.page/#moeacgx/Telegram-Panel&Date)
