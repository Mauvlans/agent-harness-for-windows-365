# Agent Harness for Windows 365

A browser workspace for **Windows 365 for Agents**. Presenters chat with an agent, watch it work on a live
Cloud PC, take control when they need to and hand it back. Sessions can be recorded, and every step the
agent takes is logged.

Each organization installs its own copy into its own Microsoft 365 tenant and Azure subscription with one
guided script. Nothing is shared between installs and the app holds no secrets.

![Session page](docs/renderings/fluent-workspace/page-session-light-1440.png)

> **Not a Microsoft product.** This is an independent open-source project that uses Windows 365 for Agents,
> Agent 365 and Azure OpenAI, several of which are in preview. It is not supported by Microsoft. Cloud PCs are
> billed to your organization through Copilot Credits while the pool exists.

## Install

### What you need

- A Microsoft 365 tenant with **Windows 365 for Agents** and **Agent 365**, a licence with a free seat for
  the agent user (for example Microsoft 365 E7), and an enabled **Copilot Credits** spending policy
  (Microsoft 365 admin center → Copilot → Cost Management).
- An Azure subscription where you can create resources **and** role assignments (Owner, or Contributor +
  User Access Administrator).
- To run the install: a tenant admin who can create agents, users, apps and Cloud PC pools (for example
  a Global Administrator).
- The [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) and `git`.

### Run the guided install

**Windows (PowerShell):**

```powershell
git clone https://github.com/Mauvlans/agent-harness-for-windows-365; cd agent-harness-for-windows-365
az login
powershell -ExecutionPolicy Bypass -File .\infra\azure\deploy.ps1
```

**Linux, macOS, WSL or Azure Cloud Shell:**

```bash
git clone https://github.com/Mauvlans/agent-harness-for-windows-365 && cd agent-harness-for-windows-365
az login
bash infra/azure/deploy.sh
```

Run `az login` in the same shell as the script. Answer each question, or press Enter to keep the default
shown in [brackets]. You can stop at any point: run the script again and it picks up where it left off.
Your answers (no secrets) are saved in `~/.agent-harness/<resource group>`.

### What the script does

1. **Resource group and image.** Uses the published image, or builds it in your own container registry
   (about 3 minutes) when the published one isn't available.
2. **Azure resources** (5–10 minutes). A virtual network, a managed identity, private storage for the
   app's data (no storage key, no public access), the `gpt-6-luna` model and the Container Apps
   environment. Prints your URL.
3. **Your tenant.** Creates the agent (blueprint, agent identity and a licensed agent user), the web
   sign-in app and the Cloud PC pool. You pick the pool size, geography and image:
   1. Windows 11
   2. Windows 11 + Microsoft 365 Apps (default)
   3. Windows 11 Developer Configuration + Microsoft 365 Apps

   The pool needs one extra Microsoft sign-in with a device code. **The pool is billed through Copilot
   Credits while it exists.** Objects that already exist with the same names are reused; answer
   `existing` to enter IDs you already have instead.
4. **Sign-in trust.** Lets the app's managed identity sign in as the agent and the web app, so the app
   holds no secrets. Also lets the web app read basic user profiles (Microsoft Graph `User.ReadBasic.All`),
   so owners can search for people on the Presenters page.
5. **Deploy.** Starts the app and waits until it answers.

When it says **Done**, open the URL and sign in. Cloud PCs can take up to an hour to provision; sessions
start once the pool shows available sessions in Intune.

## Using it

The left menu has six pages:

- **Session:** chat with the agent and watch its Cloud PC. Take control pauses the agent; Return control
  hands it back.
- **Recordings:** screenshot recordings of your sessions (kept 7 days). Play, download or delete them.
- **Saved prompts:** reusable instructions. The first three appear as chips under the chat; type `/` for
  the rest.
- **Activity:** what the app and the agent did, with filters. Errors also show a red count on the menu.
- **Presenters:** who may sign in. The people you named during install are **owners**: they can add and
  remove other presenters here. Owners can only be changed by running the installer again.
- **Settings:** light or dark theme, auto-start and idle timeout, and a **Check connections** button for
  the agent, its tools, the model and the pool.

Screenshots of every page in light and dark: [docs/renderings](docs/renderings/README.md).

## Day to day

- **Update:** `deploy.ps1 -Update` or `deploy.sh --update` gets the newest image and redeploys. Don't
  update during a session.
- **Change the Cloud PC image:** run the script again and pick another image (or edit the pool's
  provisioning policy in Intune), then reprovision: Intune → Devices → Provision Cloud PCs → Provisioning
  policies (Agents) → your pool → **Reprovision**. Windows 365 doesn't apply a new image to existing
  Cloud PCs by itself.
- **Check the connections:** Settings → **Check connections**, or from a shell:
  `script -qec "az containerapp exec -g <resource group> -n <prefix>-app --command 'dotnet AgentHarness.dll --verify-upstreams'" /dev/null`
  should show `"pass": true` for `mcp` and `model`.
- **Add or remove presenters:** Presenters page (owners). If people search says it isn't enabled, run
  `-Update` / `--update` once; it grants the sign-in app `User.ReadBasic.All`.
- **Remove:** `az group delete -n <resource group>`, then delete the pool, agent user, agent and apps in
  the Intune and Entra admin centers. The pool bills until it is deleted.

## Running costs

One always-on container (1 vCPU / 2 GiB), storage, the storage private endpoint and DNS zone (about US$8
a month), logs (30 days), model tokens and, if the image is built locally, a Basic container registry.
The Cloud PC pool is billed separately through Copilot Credits; see
[Windows 365 for Agents pricing](https://learn.microsoft.com/windows-365/agents/pricing-paygo-always-available).

## Troubleshooting

- **A step fails:** fix what the message says and run the script again; finished steps are skipped.
- **Tenant policies that turn off storage keys or public network access** are fine: the app's storage is
  private already.
- **Microsoft-internal subscriptions** need the `Microsoft.Network/AllowBringYourOwnPublicIpAddress`
  feature for the network; the script registers it.
- **"The new revision … did not start":** run `-Update` / `--update` to rebuild the image, then check
  `az containerapp logs show -g <resource group> -n <prefix>-app --tail 50`.

## Build and test

```bash
dotnet test tests/AgentHarness.Tests.csproj          # server tests (.NET 10)
npm install --prefix "$TMPDIR/harness-ui-tools" playwright && \
  NODE_PATH="$TMPDIR/harness-ui-tools/node_modules" node --test tests/ui/frontend.test.cjs   # browser tests
```

See [CONTRIBUTING.md](CONTRIBUTING.md). Report security issues privately: [SECURITY.md](SECURITY.md).

## Reference

- Decisions: [004 Browser-only channel](docs/decisions/004-browser-only-channel.md) ·
  [007 Azure hosting](docs/decisions/007-azure-hosting.md) ·
  [008 Presenters](docs/decisions/008-presenter-management.md)
- [Azure template](infra/azure/studio.bicep) · [install scripts](infra/azure)

## Credits and licence

MIT licensed ([LICENSE](LICENSE)). The code started from Microsoft's MIT-licensed
[Windows 365 for Agents playground agent sample](https://github.com/microsoft/windows-365-for-agents/tree/5ba81943a42600ec2979808ea9299f6447eb21bf/W365A-Playground-Agent);
see [NOTICE](NOTICE). Windows 365 and Microsoft 365 are trademarks of Microsoft Corporation; their use here
only describes compatibility.
