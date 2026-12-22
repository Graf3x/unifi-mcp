# Security policy

unifi-mcp holds an API key to your network console, so security reports are taken seriously.

## Supported versions

Only the latest release gets fixes. Update with `docker compose pull && docker compose up -d`, after a backup
(README, [Backup and rollback](README.md#backup-and-rollback)). If `image:` is pinned to a digest, that command keeps
the old image: verify the new release and set `image:` to its digest first ([Verifying an image](#verifying-an-image)).

## Security releases

When a security fix, or a .NET servicing update that fixes a vulnerability, is merged into `main`, a release is tagged
from `main` within 7 days. It is a patch release, `vX.Y.(Z+1)`, unless `main` also holds a new feature or a change that can
stop a working setup; then it is a minor one, `vX.(Y+1).0`, and its changelog says what to check before you update. An
in-scope vulnerability (below) also gets a GitHub Security Advisory on this repository, published with that release, naming
the affected and fixed versions.

## Verifying an image

Every release image is attested for the exact digest that passed the release gate: SLSA build provenance (built and
signed by this repository's release workflow, for the release tag) and an SPDX SBOM. Both are made before the image gets
its tags, so a release whose attestation failed has no tag to pull. With the GitHub CLI, check both
before you run it. `-R` alone accepts any attestation from this repository, so both commands also pin the workflow and
the tag. A tag can move (`latest` does with every release), so the commands resolve the tag to a digest once and check that
digest. Each step runs only if the one before it passed, so a digest is printed only once both checks pass. Run that
one: set `image:` to `ghcr.io/graf3x/unifi-mcp@<digest>` (the value printed last) in your compose file before
`docker compose pull`. A pinned digest never moves, so `docker compose pull` alone keeps the old image: repeat these
steps for each new release, and set `image:` to its digest before you pull.

```sh
digest=$(docker buildx imagetools inspect ghcr.io/graf3x/unifi-mcp:<version> --format '{{.Manifest.Digest}}') &&
gh attestation verify "oci://ghcr.io/graf3x/unifi-mcp@$digest" -R Graf3x/unifi-mcp \
  --signer-workflow Graf3x/unifi-mcp/.github/workflows/image.yml --source-ref refs/tags/v<version> &&
gh attestation verify "oci://ghcr.io/graf3x/unifi-mcp@$digest" -R Graf3x/unifi-mcp \
  --signer-workflow Graf3x/unifi-mcp/.github/workflows/image.yml --source-ref refs/tags/v<version> \
  --predicate-type https://spdx.dev/Document/v2.3 &&
echo "Verified: $digest"
```

## Reporting a vulnerability

Please report privately, not in a public issue: open the repository's **Security** tab and choose
**Report a vulnerability**. Include what you found, how to reproduce it, and the version (the image tag or commit you
run). Leave out real API keys, certificates, sign-in codes and network data.

The maintainer replies in that private thread. Once a fix is released, the advisory is published with credit to you,
unless you prefer otherwise.

## In scope

- Anything that lets a caller reach the tools, the console or the API key without being allowed: sign-in, OAuth tokens,
  the access token, the tailnet login check, the loopback mode.
- Anything that sends the API key or console data somewhere other than the caller who asked.
- The setup page: anything that shows its checks, your settings or the sign-in code to someone without the link from the
  server's log, or reaches it through the tunnel or the tailnet.
- Certificate checks being skipped or weakened.
- Writes happening without `UNIFI_ALLOW_WRITES=true` and an approval, on the confirmation form or on the approvals page.
  The form trusts the authorized client: the server sends it there, and takes the client's word that the owner ticked it.
  Within that, a write the model approved for itself through the tools is a vulnerability, and so is a form or page that
  leaves out part of the change it sends, a change sent on an answer whose `approve` is not the JSON `true`, or an approval on the page that can be given without the
  owner's sign-in cookie, from another site, or used twice or for another change. The one exception
  is the owner's own choice: with `UNIFI_ALLOW_CONFIRM_FALLBACK=true`, a client that cannot show the form writes on a
  matching `confirm`, which the model sets. That is documented as the model approving its own writes; it is not a
  vulnerability, but a `confirm` write without that setting is.
- An MCP session opened on one listener, or by one caller, being used from another (beyond what the ADR 0003 notes
  for a shared token).
- A write tool the owner left out of `UNIFI_WRITE_TOOLS`, when it is set, being listed or run, or a name in it that
  matches more than the one tool it names exactly, or that write being reached through another tool's arguments.

These are known limits, not vulnerabilities:

- **A client can forge the owner's yes on the form.** A modified client, or a program or agent that holds the caller's
  access, can send `approve: true` itself. An example is an agent with a shell on a machine that is let in: over the
  tailnet, over loopback, or with a token. It needs writes to be on and can run only the write tools you enabled
  ([ADR 0003](docs/adr/0003-stateful-sessions-for-initialize-clients.md)). Only the approvals page takes the owner's yes
  outside the client, and a client that shows the form does not have to use it. Where such an agent runs, keep writes off
  or narrow `UNIFI_WRITE_TOOLS`.
- **An access token outlives a disconnect.** After Disconnect, or after an address leaves the allow-list, a client gets no
  new tokens, but the one it holds works until it expires: an hour after it was issued, plus 2 minutes allowed for clocks.
  To cut off every client at once, stop the server, delete `./data` and start it again.
- **The LAN listener is plain HTTP.** Whoever can read or redirect traffic on that network can take `MCP_LAN_ACCESS_TOKEN`
  as a client sends it, and then has that client's access. This holds for guide 4 and the Unraid template. On Unraid the
  setup page is on the network too, so its key can be read the same way when you open its link from another machine.
- **With code sign-in, the live server log is an owner credential.** Whoever can read it can sign in as the owner. Use
  Google sign-in if others can read the log.

Weaknesses in UniFi itself belong with Ubiquiti, not here.
