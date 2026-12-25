# ApexAutoBid

A real-time car auction platform: list a car, place bids, and watch prices change live. It is a learning project for building microservices with .NET, Next.js, Duende IdentityServer and RabbitMQ, running on Docker, with Kubernetes planned.

**Status:** version 0.1.0, in development. The services, web app, Docker Compose stack and admin dashboard are done. Kubernetes and CI/CD have not been started. See [Docs/Tasks.md](Docs/Tasks.md) for progress.

## Contents

- [Features](#features)
- [Architecture](#architecture)
- [Quick start with Docker](#quick-start-with-docker)
- [Local development](#local-development)
- [Testing](#testing)
- [Configuration and secrets](#configuration-and-secrets)
- [Troubleshooting](#troubleshooting)
- [Project structure](#project-structure)
- [Documentation](#documentation)

## Features

- **Auctions:** create, edit and delete listings with 1–10 photos, a reserve price and an end date
- **Search:** full-text search with filtering, sorting and paging
- **Live bidding:** bids and the current price update on every open page without a reload
- **Accounts:** registration with email verification, plus optional Google sign-in. Anyone can browse; creating auctions and bidding need a verified email.
- **After the sale:** the winner and seller are notified, and can see each other's email address
- **Admin dashboard:** manage users, auctions, bids, site banners and auction duration limits
- **Abuse protection:** Cloudflare Turnstile on registration, and rate limiting

## Architecture

Nginx is the public entry point. API calls go through the gateway, which routes them to the services. Services share events over RabbitMQ, and each one owns its data.

```mermaid
flowchart TD
    Browser --> Nginx
    Nginx --> Web[Next.js web app]
    Nginx --> Gateway[Gateway - YARP]
    Nginx --> Identity[Identity Service]
    Nginx --> MinIO[(MinIO images)]
    Web --> Gateway
    Gateway --> Auction[Auction Service]
    Gateway --> Search[Search Service]
    Gateway --> Bidding[Bidding Service]
    Gateway --> Notification[Notification Service]
    Gateway -->|admin users| Identity
    Bidding -->|gRPC fallback| Auction
    Auction <--> MQ{{RabbitMQ}}
    Search <--> MQ
    Bidding <--> MQ
    MQ --> Notification
    Auction --> PG[(PostgreSQL)]
    Identity --> PG
    Search --> Mongo[(MongoDB)]
    Bidding --> Mongo
```

| Component | Responsibility | Built with |
|---|---|---|
| Auction Service | Listings, images, banners, platform settings | .NET 10, EF Core, PostgreSQL |
| Search Service | Search index, kept current by events | .NET 10, MongoDB |
| Bidding Service | Bids, and closing auctions when they end | .NET 10, MongoDB |
| Identity Service | Accounts, sign-in, tokens | Duende IdentityServer, ASP.NET Core Identity, PostgreSQL |
| Notification Service | Live updates to the browser | SignalR |
| Gateway Service | Routing, token checks, rate limiting | YARP |
| Web app | User interface | Next.js 16, TypeScript, Tailwind CSS, Flowbite React |

More detail, including the event flow, is in [Docs/Architecture.md](Docs/Architecture.md).

## Quick start with Docker

This runs everything in containers. You need Git and Docker with Compose v2. Ports 80 and 443 must be free, along with the infrastructure ports listed below.

**1. Clone the repository**

```bash
git clone https://github.com/cyrilth/ApexAutoBid.git
cd ApexAutoBid
```

**2. Point the development domains at your machine**

Add this line to `/etc/hosts` (on Windows, `C:\Windows\System32\drivers\etc\hosts`):

```text
127.0.0.1 app.apexautobid.local api.apexautobid.local id.apexautobid.local storage.apexautobid.local
```

**3. Build and start the stack**

```bash
docker compose -f docker/docker-compose.yml up -d --build
```

The first build takes a while. Check that the services become healthy with:

```bash
docker compose -f docker/docker-compose.yml ps
```

**4. Trust the development certificate**

The stack creates its own certificate authority. Export it:

```bash
docker compose -f docker/docker-compose.yml cp nginx:/etc/nginx/certs/ca/ca.crt ~/apexautobid-ca.crt
```

Import `apexautobid-ca.crt` from your home folder into your browser or system as a trusted authority, then restart the browser. Remove it from your trust store when you no longer need it.

**5. Open <https://app.apexautobid.local>**

### Sample accounts

Development data includes ten auctions and four users with confirmed emails: `bob`, `alice`, `tom` and `admin`. Only `admin` can open the admin dashboard, at `/admin`. Their shared development password is in [Docs/Requirements.md §8.1](Docs/Requirements.md#81-users-identity-service).

You can also register your own account. No real email is sent: open Mailpit at <http://localhost:8025> to find the confirmation link.

### Addresses

| What | Address |
|---|---|
| Web app | <https://app.apexautobid.local> |
| API documentation (Scalar) | <https://api.apexautobid.local/scalar> |
| Sign-in and registration | <https://id.apexautobid.local> |
| Mailpit (caught emails) | <http://localhost:8025> |
| RabbitMQ management | <http://localhost:15672> |
| MinIO console | <http://localhost:9001> |
| Gateway, without Nginx | <http://localhost:6001> |
| PostgreSQL | `localhost:5434` |
| MongoDB | `localhost:27017` |

RabbitMQ also uses port 5672, MinIO 9000 and Mailpit 1025. All of these `localhost` ports accept connections only from your own machine. The logins are in [docker/docker-compose.yml](docker/docker-compose.yml).

### Everyday commands

Rebuild and restart one service after a change, for example the web app:

```bash
docker compose -f docker/docker-compose.yml up -d --build --no-deps web-app
```

Follow a service's logs:

```bash
docker compose -f docker/docker-compose.yml logs -f web-app
```

Stop the stack and keep its data:

```bash
docker compose -f docker/docker-compose.yml down
```

Adding `-v` to `down` also **permanently deletes** the databases, uploaded images and certificates.

## Local development

To work on the code with fast reloads, run only the infrastructure in Docker and the applications on your machine. You also need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Node.js 22.

The two Compose files use the same ports and container names, so stop the full stack first. Each keeps its own data.

**1. Start the infrastructure**

```bash
docker compose -f docker/docker-compose.infra.yml up -d
```

**2. Trust the .NET development certificate** (once per machine)

```bash
dotnet dev-certs https --trust
```

**3. Start the services**, each in its own terminal, from the repository root:

| Service | Command | Address |
|---|---|---|
| Identity | `dotnet run --project backend/IdentityService` | `https://localhost:5001` |
| Auction | `dotnet run --project backend/AuctionService/AuctionService.API --launch-profile http` | `http://localhost:5054` |
| Search | `ASPNETCORE_ENVIRONMENT=Development dotnet run --project backend/SearchService/SearchService.API --urls http://localhost:5055` | `http://localhost:5055` |
| Bidding | `dotnet run --project backend/BiddingService/BiddingService.API` | `http://localhost:7003` |
| Notification | `dotnet run --project backend/NotificationService` | `http://localhost:7004` |
| Gateway | `dotnet run --project backend/GatewayService` | `http://localhost:6001` |

The Search Service has no launch profile, so its environment and address are set in the command. That form is for Bash; in PowerShell, set `$env:ASPNETCORE_ENVIRONMENT = "Development"` first. Databases are created and filled with sample data on first start.

**4. Start the web app**

```bash
cd frontend/web-app
npm ci
cp .env.example .env
```

Fill in the two blank secrets in `.env`:

- `AUTH_SECRET`: generate one with `openssl rand -base64 33`
- `AUTH_IDENTITYSERVER_SECRET`: the `webapp` client's development secret, in [backend/IdentityService/Config.cs](backend/IdentityService/Config.cs)

If sign-in fails on a certificate error, also set `AUTH_IDENTITYSERVER_ALLOW_INSECURE_TLS=true`. It is ignored in production. Then run:

```bash
npm run dev
```

Open <http://localhost:3000>.

## Testing

**Backend.** Run every unit and integration test from the repository root. The integration tests start temporary containers, so Docker must be running.

```bash
dotnet test ApexAutoBid.slnx
```

**Web app.** From `frontend/web-app`:

```bash
npm run lint
npx tsc --noEmit
```

**End to end.** These Playwright tests drive a browser against a running application, and **add test accounts, auctions and bids to its database**. From `frontend/web-app`, install the browser once:

```bash
npx playwright install chromium
```

Against the local development setup:

```bash
npm run test:e2e
```

Against the Docker stack:

```bash
PLAYWRIGHT_BASE_URL=https://app.apexautobid.local AUTH_IDENTITYSERVER_ISSUER=https://id.apexautobid.local npm run test:e2e
```

**API requests.** The [bruno/](bruno) folder is a [Bruno](https://www.usebruno.com) collection. Use its `Local` environment for local development, or `Docker` for the full stack.

## Configuration and secrets

- **Development credentials are committed on purpose.** They only work on your own machine. Never reuse them anywhere else.
- **Production credentials must never be committed.** Supply them as environment variables or from a secret store.
- **Settings** live in each service's `appsettings.json` and are overridden by environment variables, with `__` between levels, such as `Clients__WebApp__BaseUrl`.
- **Google sign-in** is off until both `Authentication__Google__ClientId` and `Authentication__Google__ClientSecret` are set on the Identity Service.

The full policy is in [Docs/Requirements.md §6](Docs/Requirements.md#6-deployment--infrastructure).

This project is not ready for production yet. Among other things, Duende IdentityServer needs a [license](https://duendesoftware.com/products/identityserver) for production use.

## Troubleshooting

| Problem | What to do |
|---|---|
| The browser says the certificate isn't trusted | Import the certificate authority (quick start, step 4) and restart the browser |
| `*.apexautobid.local` doesn't load | Check the hosts file entry. Some Linux systems never send `.local` names to DNS, so the entry is needed even with your own DNS server. |
| A port is already in use | Another program, or the other Compose file, is using it. Stop that first. |
| Confirmed your email, but the site still asks you to verify it | Click **Already confirmed? Refresh your status.** next to the message |
| Everyone is signed out after the Identity Service container is recreated | Expected for now: its encryption keys are not kept outside the container. Unused confirmation links also stop working. |
| `dotnet build` fails with `NU1901`–`NU1904` | NuGet found a known vulnerability in a package, and the backend treats warnings as errors. Update the package named in the message. |

## Project structure

```text
ApexAutoBid/
├── backend/            .NET services and shared event contracts
├── frontend/web-app/   Next.js app and its Playwright tests (e2e/)
├── tests/              Backend unit and integration tests
├── docker/             Compose files, Nginx, certificates, seed images
├── bruno/              API request collection
└── Docs/               Project documentation
```

The Auction, Search and Bidding services use Clean Architecture, split into `Domain`, `Application`, `Infrastructure` and `API` projects. The Identity, Gateway and Notification services are single projects.

## Documentation

| Document | Contents |
|---|---|
| [Architecture](Docs/Architecture.md) | System design, events, data and deployment |
| [Requirements](Docs/Requirements.md) | What each part must do, including security rules |
| [Tasks](Docs/Tasks.md) | Progress by phase |
| [Design guide](Docs/DesignGuide.md) | Colors, typography and layout |
| [Versioning](Docs/Versioning.md) | Version numbers and release tags |
| [Developer notes](Docs/DeveloperNotes.md) | Git branch workflow |
| [Agent guide](Docs/AgentGuide.md) | Using AI sub-agents on this project |

Work happens on `develop` and reaches `main` through squash-merged pull requests.

## License

[GNU Affero General Public License v3.0](LICENSE)
