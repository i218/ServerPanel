# ServerPanel Wiki

**English** · [Русский](Home-RU.md) · [Download](https://github.com/i218/ServerPanel/releases/latest)

ServerPanel is a Windows tray application for monitoring and controlling small services: bots, websites, background processes and dedicated game servers. The documented baseline is **1.22.0**.

## Start here

1. [Install and open the panel](Getting-started.md).
2. [Add a local executable](Local-services.md), or [connect an existing application](Host-integration.md).
3. Inspect Status / Output, Commands / Messages and Events.
4. Enable [remote accounts](../accounts.md) and [direct/VPN/relay access](../remote-panel.md) only when needed.

## Guides

| Topic | Guide |
|---|---|
| Installation, tray, paths and settings | [Getting started](Getting-started.md) |
| Local profiles, restart, health, environment and login startup | [Local services](Local-services.md) |
| Heartbeat, sessions, commands, messages and output API | [Host integration](Host-integration.md) |
| Parent/child grouping and controller-owned branch commands | [Host trees and MIE integration](../host-hierarchy.md) |
| Colors, filters, repeated logs, stdin and scrolling | [Console and input](../инструкции/консольный-ввод.md) |
| Invitations, roles, sessions, audit and owner setup | [Accounts](../accounts.md) |
| Endpoints, domains/IP/VPN and connection SDK | [Remote access](../remote-panel.md) |
| Signed remote actions and reconnect semantics | [Remote control](../remote-control.md) |
| Optional relay server and outbound connector | [Relay](../relay.md) |
| Backup, migration and restoration | [Backup and recovery](Backup.md) |
| Public GitHub release updater | [Updates](../auto-update.md) |
| Common problems and diagnostic files | [Troubleshooting](Troubleshooting.md) |

## Current scope

The shipped components are the Windows desktop panel, optional Windows/Linux relay, SecurityTool and the connection library. A website and Android app are **not shipped yet**. The panel remains oriented toward local management; remote access is optional.

A connected host executes its own commands. A local profile is a process launched by the panel. Registering a heartbeat does not give the panel ownership of an arbitrary running process, and a parent link does not grant permissions.

[Source repository](../../README.md) · [Release packages](../../releases/README.md) · [Maintaining this Wiki](README.md)
