<table align="center">
  <tr>
    <td align="center" width="240">
      <img src="https://raw.githubusercontent.com/scryer-media/scryer/main/apps/scryer-web/public/scryer-logo.svg" alt="Scryer logo" width="180" />
    </td>
    <td align="center" width="100">
      <h1>+</h1>
    </td>
    <td align="center" width="240">
      <img src="https://raw.githubusercontent.com/jellyfin/jellyfin-ux/master/logos/SVG/jellyfin-icon--color-on-light.svg" alt="Jellyfin logo" width="180" />
    </td>
  </tr>
</table>

<h1 align="center">Scryer for Jellyfin</h1>

<p align="center">
  Scryer-powered discovery, requests, calendar, and download status inside Jellyfin.
</p>

Scryer for Jellyfin adds Scryer features directly to the Jellyfin web interface. Each
Jellyfin user connects their own Scryer account through OAuth; the plugin does not use a
shared Scryer identity or ask users for their Jellyfin password.

This project is currently Alpha software. Its behavior and security contract are defined
by [RFC 153](https://github.com/scryer-media/scryer-docs/blob/main/plans/153-jellyfin-plugin-scryer-alpha-rfc.md).

## What it provides

- Discovery and search backed by Scryer's catalog.
- Jellyfin 12 native library search enriched by Scryer metadata matches.
- Jellyfin 12 native movie and series recommendations powered by Scryer.
- Movie, series, and anime request workflows governed by Scryer permissions.
- A calendar of upcoming media.
- Read-only active-download and download-history views.
- Native Scryer Discovery browsing and heart-to-add/request on stock Android TV 12+.
- Per-user OAuth connections with S256 PKCE and rotating refresh grants.
- Jellyfin theme and custom-CSS compatibility through the retained
  `Web/scryer-styles.js` runtime layer.

Scryer remains the authority for library visibility, request permissions, approval, and
title management. Being a Jellyfin administrator only grants access to plugin
configuration; it does not grant Scryer permissions.

## Requirements

- Jellyfin 12 or 10.11.x, with a separate build for each server line.
- The bundled Jellyfin web client for Scryer pages; Modern and Legacy layouts are supported.
- The current Scryer release, including its built-in Jellyfin plugin OAuth setup.
- Browser-reachable HTTPS URLs for Scryer and Jellyfin. Plain HTTP is accepted only for
  loopback development; private-network HTTP for the internal Scryer connection requires
  an explicit insecure opt-in.
- A separate Scryer account for each person who will use the plugin.
- Android TV discovery requires Android TV 12/API 31 or newer because its stock image
  decoder supplies the AVIF support used by Scryer posters.

Native search and recommendations use Jellyfin's server APIs and are available to clients
that use those APIs. Scryer pages require the bundled web client; unrelated third-party web
interfaces are not supported.

### Jellyfin 12 native integration

**Enhance Jellyfin library search with Scryer** adds metadata matches to normal Jellyfin
search. Existing Jellyfin results remain available, and upstream failures fall back to
those results. The provider resolves external IDs to existing movies and series without
creating catalog placeholders or library rows. Jellyfin applies the user's library,
parental-rating, and tag restrictions to the final results.

**Use Scryer for More Like This and native recommendations** registers Scryer as a remote
similarity provider for movies and series. Also enable **Scryer** in each Jellyfin library's
similar-item providers and place it first if its recommendations should take priority.
Jellyfin resolves the recommended external IDs to titles in that user's visible library.

Both integrations require **Enable discovery** and the current user's own Scryer grant.
No shared Scryer identity is used, and per-user recommendations never enter Jellyfin's
shared persistent remote-provider cache. These integrations are available only in the
Jellyfin 12 build; 10.11 retains Scryer's web pages and optional Android TV channel.

Use **Discover** for titles that are not in Jellyfin yet and for adding or requesting them.
On Modern Jellyfin, **Scryer** sits in the app bar next to your libraries (and in the
menu drawer on narrow screens), with tabs for each page; Legacy keeps the sidebar links. Calendar, downloads, requests, account linking, and custom-theme styles work in both.

## Install the plugin

### From the Jellyfin plugin catalog

In Jellyfin, open **Dashboard > Plugins > Repositories**, add a repository named
`Scryer`, and use this manifest URL:

```text
https://raw.githubusercontent.com/scryer-media/jellyfin-plugin-scryer/main/manifest.json
```

After saving the repository, leave and reopen **Plugins** (or reload the page) so the
already-open catalog does not keep its previous package list. Install **Scryer**, restart
Jellyfin, and confirm **Dashboard > Plugins** reports Scryer as **Active**. The
repository manifest describes the currently published packages; unreleased source changes
are not included. Use the `main` URL above rather than a feature-branch manifest URL.

### From a release archive or local build

Download the plugin archive from the repository's Releases page and extract its DLL into
a dedicated Scryer directory beneath Jellyfin's plugin directory, then restart Jellyfin.
Each release provides a version ending in `.0` for Jellyfin 10.11 and `.1` for Jellyfin 12;
choose the matching archive. The catalog selects the compatible package automatically.
The higher Jellyfin 12 revision also lets it replace the 10.11 package after a server upgrade.
The exact plugin directory is installation-specific; Docker installations normally
persist it beneath the container's `/config/plugins` mount.

To build the current checkout instead:

```sh
dotnet build -c Release --no-restore
```

Copy `bin/Release/net10.0/Jellyfin.Plugin.Scryer.dll` for Jellyfin 12, or
`bin/Release/net9.0/Jellyfin.Plugin.Scryer.dll` for Jellyfin 10.11, into the same dedicated
plugin directory and restart Jellyfin. The browser assets are embedded in the DLL; do not copy
the `Web` directory separately.

## Set up Jellyfin plugin OAuth in Scryer

Current Scryer releases include guided OAuth setup for the Jellyfin plugin. Scryer derives
the exact callback, creates the correctly scoped public OAuth client, and provides the
client ID needed by the plugin. No client secret or manual custom-application form is
required.

1. Determine the browser-visible public Jellyfin base URL, including its HTTPS port when
   it uses a non-standard port, such as `https://jellyfin.example.com:8443`.
2. In Scryer, open **System > Security & Access > OAuth applications** and find
   **Jellyfin plugin OAuth**.
3. Enter the public Jellyfin base URL. Scryer displays the derived callback:

   ```text
   <public-jellyfin-url>/Scryer/Auth/Callback
   ```

4. Select **Create Jellyfin plugin client**. If one eligible client already uses that
   exact callback, Scryer safely reuses it instead of creating a duplicate.
5. Copy the displayed OAuth client ID into the Jellyfin plugin settings.

If Scryer has exactly one enabled Jellyfin media-server connection matching the same
public URL, with account linking and its API key configured, the setup also reports
automatic account linking as ready. That media-server connection is a convenience: it
can prefill the URL and enable automatic identity linking, but it is not required to
create the plugin OAuth client or configure the plugin.

## Configure the plugin in Jellyfin

Open **Dashboard > Plugins > Scryer** and enter:

1. **Internal Scryer URL** — the address the Jellyfin server can reach. In a macOS or
   Windows Docker development setup this may resemble
   `http://host.docker.internal:18480`; enable insecure internal HTTP only on an
   isolated, trusted development network.
2. **Public Scryer URL** — the Scryer address users' browsers can reach for OAuth
   authorization, normally an HTTPS URL such as `https://scryer.example.com`.
3. **Scryer OAuth Client ID** — the public client ID created in Scryer. This is not a
   secret.
4. **Public Jellyfin URL** — the exact browser-visible Jellyfin base URL, normally an
   HTTPS URL such as `https://jellyfin.example.com`.
5. Enable the desired Discovery, Requests, Calendar, and Downloads pages.
6. Save the configuration.

The plugin derives this callback from the public Jellyfin URL:

```text
<public-jellyfin-url>/Scryer/Auth/Callback
```

The callback displayed by Jellyfin must exactly match the callback displayed by the
Scryer OAuth client. URLs must be absolute HTTP(S) URLs without credentials, query
strings, or fragments.

After saving, select **Run diagnostics**. A healthy result confirms configuration, OAuth
metadata, the required GraphQL contract, and Jellyfin web injection. Diagnostics are
read-only and intentionally omit credentials, OAuth material, response bodies, and
linked-user identities.

## Connect a user

Each person completes these steps independently:

1. Sign in to Jellyfin with their own Jellyfin account.
2. Open **Scryer** from the Jellyfin app bar (Modern layout) or sidebar (Legacy layout).
3. Select **Connect Scryer**.
4. Sign in to Scryer and approve the requested access.
5. Return to Jellyfin and confirm that the page reports **Scryer connected**.

The browser never receives the stored Scryer refresh grant. Switching Jellyfin users
changes the active plugin identity, cache, permissions, and Scryer grant. Do not share a
Jellyfin login between people who need separate Scryer identities.

## Android TV discovery

The Android TV discovery channel is **off by default**. Turn it on with **Enable the
Android TV discovery channel** on the plugin configuration page; it also requires
**Enable discovery**.

It is opt-in because a Jellyfin channel is not a live view. Jellyfin persists every
channel item it fetches as a row in its own library database, separately for each Jellyfin
user, and re-fetches them from the daily **Refresh Channels** scheduled task. On a server
with many users this creates a correspondingly large number of rows.

How much the channel publishes is bounded, because Scryer's discovery query takes no size
arguments and the server decides how many sections and titles to send. **Total titles to
publish** is the governing budget per Jellyfin user, defaulting to 200 and never exceeding
1000: rails are filled in order until it is spent, and the rail that crosses the line is
cut short. **Android TV rails to publish** caps the rail count, defaulting to 40 and never
exceeding 60. **Titles per rail** caps each Scryer discovery section, defaulting to 20 and
never exceeding 100; **More like...** rails always hold five. All three are applied before
Jellyfin sees the response, so they bound the rows and posters stored on the Jellyfin
server rather than merely what a television draws. Lowering a limit also makes the rails
and titles it excluded unreachable, so an old folder id cannot reopen them.

The plugin retracts the rows it caused. A cleanup sweep runs once at server startup and
again whenever the plugin configuration is saved. With the channel off it removes every
Scryer discovery channel item Jellyfin has stored, together with the metadata directories
and downloaded posters that belong to them. With the channel on it removes the legacy
`Series` rows written by 0.1.14.0, which shipped the channel enabled, and any guidance stub
such as **Connect Scryer in Jellyfin Web**; the current channel emits container folders
only, so favourites set on valid entries survive. The sweep skips rows it cannot delete,
records them in the log, and is safe to repeat. The empty **Scryer Discovery** channel
entry itself is a Jellyfin-owned object: Jellyfin recreates it on every **Refresh
Channels** run, so the plugin never deletes it.

A guidance stub describes a moment rather than content, so it must not outlive that moment.
Jellyfin retires a channel row only when it re-queries the channel, and it re-queries only
when the channel's cache key changes or its own three-hour cache lapses. The cache key
therefore includes whether that Jellyfin user has a stored Scryer grant, so connecting
Scryer immediately invalidates a **Connect Scryer in Jellyfin Web** card rather than
leaving it on screen for a connected user. While a guidance card is the latest thing the
channel published for a user, the key also rolls every five minutes, so a transient
**Scryer Discovery unavailable** is re-checked promptly instead of being served from
Jellyfin's cache for three hours. Because Jellyfin lists library rows on a cache hit
rather than asking the channel again, the cleanup sweep also clears the channel's cached
responses whenever it removes rows; otherwise a cached card whose row is gone renders as
an empty channel.

A guidance card only ever answers the channel's root query. Opening a card in a client
asks the channel for the card's children, and answering that with the card again makes
Jellyfin persist the row as its own parent, after which Jellyfin 10.11 recurses through
that parent chain while computing the inherited parental rating until the server process
dies of a stack overflow. The channel returns nothing for such a query, and never lists
any item as a child of itself.

Every guidance card also explains itself in the Jellyfin log. A **Scryer Discovery
unavailable** card is written at warning level together with the Scryer failure code that
produced it, such as `scryer_offline` or `invalid_response`, so a card on a television
corresponds to a line an administrator can act on. A user who has simply not linked an
account yet is an ordinary state and is recorded at debug level instead.

Once enabled, the unmodified Jellyfin Android TV client exposes **Scryer Discovery** as a
channel tile under **My Media**. Android TV users must first link the same Jellyfin user to
Scryer by following **Connect a user** in Jellyfin Web; the television does not run a
separate OAuth flow.

Open the channel to browse up to twenty **More like...** rails of five titles each,
derived from that Jellyfin user's most recently watched movies and series, followed by
their available Scryer discovery sections, all within the total-title budget. The
**More like...** lookups reach Scryer as one GraphQL operation per external-id namespace
carrying every seed's ids (at most thirteen operations for twenty titles), and any larger
batch the plugin ever sends is split into consecutive requests of at most fifty
operations, because Scryer meters every operation in a batch against the caller's API
quota and rejects the whole batch once it is spent.
Titles intentionally appear as non-playable container folders, including movies, so the
stock client does not offer a broken Play action for media that is not yet present and
Jellyfin does not store them as real Series entries or run external metadata lookups
against their names.

Use the standard Favorite heart on a title to send it to Scryer:

- With `MANAGE_TITLES`, the title is added directly to the single compatible default
  Scryer library.
- Otherwise, with `REQUEST`, a normal media request is submitted.
- The default library must have its appropriate default quality profile configured.
- Successful actions keep the heart selected. Clearing the heart does not remove or
  cancel anything in Scryer; it only permits a later retry.
- The library is chosen by Scryer's content type, so an anime recommended as a plain
  series still goes to the anime library.
- **More like...** rails come from Scryer's title graph, which is wider than its
  discovery store, so a rail title may have no discovery detail. Each row therefore
  carries the ids Scryer matched it on, and the action falls back to those, plus the id
  in the row's own key, when the detail lookup returns nothing.
- Jellyfin stores a channel row's provider ids only when it first creates the row, so a
  row's id also covers its kind and stored ids. When Scryer reports a title differently,
  the channel publishes a fresh row and Jellyfin retires the old one on the next refresh.

The action always uses `MONITORED`. Jellyfin displays a native success or failure message
on the active user's clients. Scryer's AVIF posters are handed to Jellyfin unchanged.
Jellyfin downloads and caches each poster, and because its server-side Skia encoder cannot
transcode AVIF it serves the original bytes regardless of the requested size, so the
Android TV 12+ client decodes them itself. Older clients show placeholder artwork.

## Permissions and feature flags

Pages and actions follow the connected Scryer user's library grants:

- `VIEW` permits visible library data, calendar, and read-only downloads.
- `REQUEST` permits request submission.
- `AUTO_APPROVE_REQUESTS` controls automatic approval in Scryer.
- `MANAGE_TITLES` permits supported request and title-management actions.

Disabling a feature in the plugin removes its capability and causes its direct plugin
endpoint to reject use. It is not merely a cosmetic navigation setting.

## Troubleshooting

- **Scryer is missing from the plugin catalog:** confirm the repository is enabled and
  uses the exact `main` manifest URL above, then leave and reopen **Plugins** or reload
  Jellyfin Web. If it is still missing, run **Dashboard > Scheduled Tasks > Update
  Plugins**, wait for completion, and reload the catalog.
- **Scryer pages do not appear:** confirm the plugin is enabled, restart Jellyfin after
  installation, use the bundled Jellyfin web client, and run plugin diagnostics.
- **Callback mismatch:** copy the exact calculated callback; check scheme, hostname,
  port, path prefix, and reverse-proxy configuration on both sides.
- **OAuth opens but cannot return:** verify that the browser can reach both public URLs
  and that the public Jellyfin URL is the same origin the user opened.
- **Diagnostics report an OAuth metadata code:** `missing_capability` names a feature
  the Scryer release does not advertise, so update Scryer. `invalid_endpoint` and
  `inconsistent_endpoint` name a metadata field that Scryer published with an unusable
  address; set Scryer's public URL (or the proxy's forwarded host and scheme headers) so
  it advertises one consistent origin. Scryer's advertised origin does not have to match
  the internal or public URL configured in the plugin.
- **Diagnostics cannot reach Scryer:** verify the internal URL from the Jellyfin server
  or container, not only from the browser. Do not substitute the public URL unless it is
  also reachable from Jellyfin.
- **Permission denied or pages are missing:** inspect the connected Scryer user's library
  grants. Jellyfin administrator status does not add Scryer permissions.
- **Posters or links use the wrong host:** verify the public Scryer URL separately from
  the internal server-to-server URL.

## Security model

The inherited shared API-key transport is intentionally not used for normal plugin
operation. Each feature request resolves the currently authenticated Jellyfin user's own
protected Scryer grant. Authorization Code with S256 PKCE is one-time, browser-bound, and
short-lived; access tokens remain memory-only and refresh grants are stored server-side
in protected form.

Do not restore a shared Scryer API key as a troubleshooting workaround. Do not expose the
internal Scryer URL, Jellyfin administrator API key, OAuth grants, or plugin data directory
to untrusted clients.

### Encrypted grant storage

Protected refresh grants live in `<jellyfin data>/plugins/scryer/oauth-grants`, and the
encryption key ring that reads them lives in `<jellyfin data>/plugins/scryer/keys`. The
plugin owns this key ring rather than using Jellyfin's own DataProtection provider,
because that provider is ephemeral whenever the server runs without a writable user
profile — the standard Docker deployment — which would silently disconnect every linked
user on each restart.

Back up both directories together and restore them together. If the key ring is lost or
replaced, existing grants can no longer be decrypted: the plugin renames each affected
record with an `.undecryptable-<timestamp>` suffix instead of deleting it, logs one
warning, and every affected user must reconnect Scryer from Jellyfin Web.

## Theme compatibility

`Web/scryer-styles.js` is an intentional compatibility layer, not a generated artifact.
It installs minimal, idempotent layout rules while relying on Jellyfin component classes
so active themes and server custom CSS continue to shape the UI. Browser-runtime changes
must retain it in the ordered injection path and preserve the single `scryer-style`
installation guard.

## Development and validation

Use the .NET 10 SDK, with the .NET 9 runtime also installed for 10.11 self-tests.
The project targets `net9.0` with Jellyfin 10.11.11 packages and `net10.0` with Jellyfin
12.0.0 packages. With the approved package cache restored, validate both targets with:

```sh
dotnet build -c Release --no-restore
dotnet run --project tests/Scryer.Plugin.SelfTest -c Release -f net9.0 --no-restore
dotnet run --project tests/Scryer.Plugin.SelfTest -c Release -f net10.0 --no-restore
node --test Web/tests/scryer-browser-lifecycle.test.js Web/tests/scryer-runtime.test.js
```

To verify the published repository through Jellyfin's real package installer, run the
Docker smoke test (requires Docker, curl, jq, and Python 3):

```sh
tests/catalog-install-smoke.sh
JELLYFIN_IMAGE=jellyfin/jellyfin:12.0 tests/catalog-install-smoke.sh
```

The smoke test starts a clean instance of the selected Jellyfin version, discovers Scryer through the
public `main` manifest, installs the archive, restarts Jellyfin, and verifies that the
plugin is active and serves the current OAuth configuration page rather than the legacy
API-key page. Pass another manifest URL as the first argument when validating a candidate
repository. It retains its stopped container and local state by default. Set
`SCRYER_EXPECT_VERSION` and `SCRYER_EXPECT_ABI` to assert catalog selection explicitly.

Real-instance validation should use multiple Jellyfin users mapped to distinct Scryer
users with different permissions. Do not test against production without separate,
explicit environment authorization.

## License and source adaptations

The plugin is GPL-3.0-only. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md).

The Jellyfin mark shown above is the official SVG from the
[Jellyfin UX repository](https://github.com/jellyfin/jellyfin-ux/tree/master/logos/SVG);
Jellyfin is a trademark of its respective owner.

SeerrFin is an MIT-licensed UX oracle and Jellyfin Enhanced is a GPL-3.0 integration
oracle. Behavioral study does not require a notice. Before copying or substantially
adapting source from either project, follow [NOTICE.md](NOTICE.md) in the same change.
