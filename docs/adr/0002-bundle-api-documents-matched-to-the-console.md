---
status: accepted
---

# Bundle the API documents and match one to the console

Until 0.13 the server was built on one API document, Ubiquiti's official 11.0.97. A console on another version got
11.0.97's tools anyway: an older console was offered operations it did not have, and a newer one, such as the owner's
early-access 11.1.50, had operations and fields the server did not know about. Ubiquiti's official documents stop at
11.0.97. Its early-access, release-candidate and many general releases have none. And the API's contract (its
operations and their shapes) changes inside patch series as well as between minors.

## The decision

- **Bundle the documents, unchanged.** `openapi/network/` holds one document per contract, from 10.0.162 up: 14 of
  them, 10.0.162 to 11.1.58, about 4.5 MB in upstream's exact bytes. 8 are official copies (developer.ui.com, and
  apidoc-cdn.ui.com for 10.1.68). 6 are community copies from `beezly/unifi-apis`, a one-maintainer mirror of the
  documents consoles carry, each pinned to a commit and a sha256. `manifest.json` records each document's source, URL,
  commit, blob, sha256 and contract hash. It also holds the map from every known console version to its document, the
  default (the newest official document), and lists generated from the documents. A merged catalog would be a tenth
  of the size, but it needs a generator whose bugs would quietly give one version wrong schemas, and its result could
  not be checked against a source.
- **Official first.** A community copy is used only for a contract no official document has, and an official copy
  replaces it as soon as Ubiquiti publishes one. `UNIFI_API_DOCUMENT=official` leaves the community copies out;
  `UNIFI_API_DOCUMENT=<version>` pins one document.
- **Match at startup, from the console alone.** The server makes one `GET /v1/info`, 5 seconds, with no retry, over a
  transport of its own that has the same certificate pin. Its failure never stops startup. The console's version must
  be major.minor.patch; anything after the patch is ignored, and a version without one cannot be read. The server
  uses the document of that exact version, else the document of the nearest lower known version (no operation has
  ever been removed, so everything that document lists is on the console). A console newer than every known version
  gets the newest document, and one older gets the oldest, each with a warning. A version that cannot be read gets the
  default, with the reason.
- **The tool list is fixed for the process.** Clients cache it, and a 2026-07-28 request is served statelessly, with
  no session the server could tell of a change (only clients that use the initialize handshake get one, ADR 0003), so
  there is no `list_changed` and no swap. After startup, every answer to `/v1/info` (from `unifi_status`,
  the setup page, or `get_info` through `call_read_operation`) updates the server's reading. `describe_operation`,
  `search_operations` and the checks on `call_read_operation` then use the document that fits it, parsed when first
  needed and kept. They name a read as `call_read_operation`'s fixed enum has it: on a document from before a rename,
  a read whose old name the enum lacks goes by its new name, which runs it. The write tools stay as chosen at
  startup, and `unifi_status` says to restart when the console now maps to another document. This also covers a
  console that was still booting when the server started.
- **Writes.** `UNIFI_WRITE_TOOLS` is checked against the writes of every bundled document: a name in none stops the
  server, and a name only a newer document has is a warning. A write that so far only community copies have stays
  off until the owner names it; it joins the default set once an official document has it. Today that is the four
  hotspot guest writes of 11.1.56.
- **Redaction** hides the fields any bundled document marks secret, per operation, from a list the manifest keeps. Two
  fields 11.1.56 marks only because their descriptions mention a password (`ssid` and `chosenByGuest` in "Hotspot
  guest personal WiFi password") are exceptions, each recorded with its reason. The check fails if a newer document
  drops a marking. The contract leaves descriptions out, so `add` can keep one copy of a contract and drop another
  that differs only in a description that marks a field; it then fails, naming the field and the copy that marked it
  and changing nothing on disk, when a field the list hid before, or one the incoming copy marks, would no longer be
  hidden in that operation's answers (the list has it under no other schema, and the name rule does not cover it). The
  list is found by operation ID across the bundle, so a marking under the name a listed rename gives the operation does
  not stand in: verify wants a document that still serves the old name.
- **Never fetched at run time.** The server talks to the console and nothing else. Documents come in only through
  `dotnet run --project tools/ApiDocuments -- add <version>` in a pull request the owner reviews, and `verify` runs offline in CI. It checks the
  pins, the sources, safe paths and methods, that tool names and paths hold still across documents (apart from the two
  listed renames), that no name clashes with one of the server's own tools, and that the generated lists are current.
  A test keeps the sources' names out of `src/`, and `UnifiClient` ignores every document's `servers`.
- **The Fleet build** carries `openapi/network/` in its context, covered by `deploy/SHA256SUMS`, instead of
  downloading from developer.ui.com, which has no copy of the community-only versions.

## What it costs

- The server grows by about 4 MB of embedded documents. Only the documents in use are parsed: the startup one, and any the console moves to.
- A new UniFi Network version is covered only after the mirror picks it up (usually 0.6 to 2.4 days, once 24), the
  owner takes it in, and a release ships it. Until then the nearest lower document serves it.
- The community copies have no license. They are Ubiquiti's own documents, byte for byte, as this repository already
  redistributed 11.0.97. The mirror is credited in the README. `UNIFI_API_DOCUMENT=official` keeps the server from
  choosing a community copy; the copies are still in the build.
- A nearest lower document can lack a field that a newer console requires. For example, the firewall policy's source
  and destination require `zoneId` from 10.1.78, where 10.1.68 had `firewallZoneId`; a 10.1.78 console with
  `UNIFI_API_DOCUMENT=official` gets 10.1.68. The server does not check request bodies, so the console refuses such a
  request with its own error.

## Later

- 0.15 (built): a daily check, `.github/workflows/api-documents.yml`, that only detects new or changed documents from
  names, blob shas and history, never reading one, and keeps one issue current; `add` classifies a document against
  the nearest lower one; `verify` refuses a removed enum value or a changed path parameter, as it does a removed
  operation, unless the manifest's `removals` say why; the smoke-check script; and digest pins. New documents still
  come in only through the owner's pull request.
- 2026-12-17: the bundle has 16 documents, 10.0.162 to 11.2.48, and the default is the official 11.1.61. The four
  hotspot guest writes of 11.1.56 became official in 11.1.61, so no write is community-only now and they are in the
  default set.
- A local document file, or the console serving its own document, would cover a brand-new build without a release.
  Neither is planned.

Accepted by the owner on 2026-11-30, for 0.14.
