# Security policy

Printly is made by MiniTools.Team. It runs a print server on your local network, so we take security reports seriously.

## Supported versions

Only the latest release receives fixes. Please update before reporting.

## Reporting a vulnerability

Please **do not open a public issue** for security problems. Instead, use GitHub's private reporting: open the repository's **Security** tab and choose **Report a vulnerability**.

Include what you found, the Printly version and platform (Windows or Linux), and steps to reproduce. We aim to reply within 7 days and to ship a fix, or a clear plan, within 30 days.

## Scope and design notes

- The IPP server (TCP 631, or 8631/8632/18631) and Bonjour responder (UDP 5353) are meant for the local network. The Windows installer limits its firewall rules to the local subnet.
- The settings page listens on `127.0.0.1` only and requires a per-install bearer token.
- The Windows service runs as `LOCAL SERVICE`, not as an administrator.
- Printing is unauthenticated by design (like AirPrint printers): anyone on your local network can print to shared printers. Turn sharing off per printer in settings if that's a concern.

Out of scope: attacks that require an attacker already running code on the PC, and denial of service by flooding the local network.
