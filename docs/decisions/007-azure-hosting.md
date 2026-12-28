# ADR 007 — Host the Harness in the customer's Azure (Container Apps)

Status: accepted.

## Decision

Each organization runs its own copy in its own Azure subscription, installed by its own admin with the
guided script (`infra/azure/deploy.ps1` / `deploy.sh`). No external sign-in gate, reverse proxy or tunnel.

- **Azure Container Apps**, consumption plan, **exactly one replica** (`minReplicas = maxReplicas = 1`,
  single revision mode). The session journal is single-writer by design.
- **Azure Files** share mounted at the state root (`dir_mode=0700,file_mode=0600,uid=1654`) for the
  journal, turn store, profiles, recordings and data-protection keys.
- **Private storage, no secrets.** Many tenants enforce policies that turn off storage account keys and
  public network access, so the template complies with them by default:
  - a VNet (`10.240.0.0/16` by default, parameter `vnetAddressPrefix`) with a `/23` delegated to Container
    Apps and a `/28` for private endpoints;
  - storage with `allowSharedKeyAccess: false`, `publicNetworkAccess: Disabled`, SMB OAuth, a private
    endpoint and a `privatelink.file.<suffix>` DNS zone;
  - the environment mounts the share with its **user-assigned managed identity** (role
    *Storage File Data SMB MI Admin*).
- **Managed identity everywhere:** Azure OpenAI through *Cognitive Services OpenAI User*; the agent
  blueprint and the web sign-in app through federated identity credentials from the managed identity.
- **Model:** a low-cost Azure OpenAI model with image input and function tools on the Responses API
  (default `gpt-6-luna`). Check price and regional availability at install time.
- **Ingress:** external HTTPS on the Container Apps FQDN; the platform ingress range is the only trusted
  proxy network.

## Verified behaviour

- `chmod 0700` and owner-only modes read back correctly on the share; `fsync` + rename-over works.
- An exclusive lock on the journal is refused to a second holder on the same and on another replica,
  so a second replica (for example during a revision swap) fails to start instead of writing concurrently.
  After a hard node loss the SMB handle can hold the lock until it times out; the replica restarts until then.
- In the container the share mounts as `vers=3.1.1,sec=krb5` through the private endpoint; a revision
  restart keeps the same data-protection keys and re-takes the journal lock.
- `--verify-upstreams` passes for the tools service (MCP) and the model through the managed identity.

## Rejected

- **App Service (Linux):** `/home` is also SMB-backed and adds nothing over Container Apps for one container.
- **Azure VM + Docker:** least code change, but brings OS patching back to the customer.
