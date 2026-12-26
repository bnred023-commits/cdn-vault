# No More PDFs in SQL: CDN Vault

> **Live Case Study:** [View the 6-scene interactive walkthrough →](https://bnred023-commits.github.io/katie_/projects/media-cdn/)

**TL;DR**
- Moved uploaded PDFs out of SQL Server into an existing edge CDN; the database now stores only small pointers.
- Private by default, with risky file types blocked, files streamed through the API, and 10-minute signed links.
- A read-only audit confirmed that no old file data was left in the database on QAS (test environment) data.

An anonymized case study and reference pattern showing how to move uploaded PDFs and media out of SQL Server into an existing internal edge CDN while keeping strict privacy, upload hardening, low API memory usage, and verifiable database cleanliness.

> **Note:** This repository is a reference pattern for reading, not a runnable project (no `.csproj`). All sample code is sanitized and standalone; domain names (`cdn.example.com`, `jobportal.example.com`), keys (`9f8a••••3c1d`), and server identifiers are fictionalized.

## The Problem

A job portal API stored uploaded PDFs (resumes, transcripts, and verification documents) directly inside SQL Server (`varbinary(max)`). Over time:

- The database bloated and backups slowed down.
- Every download loaded the entire file into server memory (RAM).
- There was no consistent extension/MIME block-list before storage.
- Legacy storage patterns mixed raw bytes, pointers, and direct URLs.

## Solution Overview

Instead of reinventing storage, this pattern integrates with an existing shared **Edge Media CDN** and keeps only lightweight references and protected metadata in SQL Server.

```mermaid
flowchart LR
    UI["1. React + TypeScript<br/>(Zero secrets in UI)"] --> API["2. .NET 10 API<br/>Auth · Validation · HMAC Signing<br/>HTTP Streaming Proxy"]
    API --> DB["SQL Server<br/>dbo.MediaAssets<br/>Metadata + backend-only keys"]
    API --> CDN["Edge Media CDN<br/>cdn.example.com<br/>Uploaded files (binary)"]
    UI -. "Direct: Signed URL (10m GET)<br/>presigned (>100MB PUT)" .-> CDN
```

## Example: Before vs After in SQL

### Before (Legacy)

| Id | FileName | FileData |
|---|---|---|
| `1` | `resume.pdf` | `[12 MB PDF bytes in SQL]` |

### After (With CDN)

**Document table** (e.g. `UserProfileDocuments`)

| Id | FileName | Pointer |
|---|---|---|
| `1` | `resume.pdf` | `cdn:a1b2c3...` |

**`dbo.MediaAssets`**

| Id | CdnId | CdnAccessKey | Metadata |
|---|---|---|---|
| `a1b2c3...` | `xyz-999` | `9f8a••••3c1d` | `pdf · 12 MB · private` |

The actual file (`resume.pdf`, 12 MB) lives on the Edge Media CDN (`cdn.example.com`). `CdnAccessKey` above is a fictional masked sample; the C# entity excludes it from API responses with `[JsonIgnore]`.

## Key Design Decisions

1. **Default Private:** Every upload defaults to `private` unless explicitly marked `public` (e.g. logos or news covers).
2. **Upload Gatekeeper:** Layers an extension and MIME block-list (`.exe`, `.html`, `.svg`, `.js`, `.php`) over the allow-list before anything reaches the CDN.
3. **Size-Aware Uploads:** Files under `100 MB` upload via `POST` through the API; larger files use a 2-step `presigned URL` (`PUT`) straight to the CDN so large payloads never stall the API.
4. **Dual Private Delivery Modes:** Supports both **Proxy Stream** (default) and **Signed URL** (`10m UTC TTL`).
5. **Audit & Verification:** Logs read/sign events and ships a read-only `--storage-audit` CLI flag that can run anywhere, including inside a Docker container console.

## Delivery Modes & Trade-offs

| Mode | Visibility | URL Shape | Auth & Expiry | Best For |
|---|---|---|---|---|
| **Direct CDN URL** | `public` | `cdn.example.com/media/{CdnId}` | No login · No expiry | Logos, public news covers |
| **Proxy Stream** *(default)* | `private` | `jobportal.example.com/api/files/{id}` | Fresh auth every request · 60s internal link | Instant revoke, hiding CDN URLs, downloads |
| **Signed URL** (`?mode=url`) | `private` | `cdn.example.com/media/{CdnId}?expires=...&sig=...` | Auth to issue · Fixed 10m UTC TTL | Offloading large previews & videos |

### Why not just Signed URL everywhere?

- **Proxy Stream (default)**
  - **PRO:** Instant access revocation & hidden CDN URLs.
  - **COST:** Uses a bit of API bandwidth.
- **Signed URL (10m UTC)**
  - **PRO:** Offloads large files straight to CDN.
  - **COST:** Link stays valid until the 10-minute expiry passes.

## Who Did What (App Layer vs Infra)

| Application Layer (Built Here) | System / Infra (Provided) |
|---|---|
| `dbo.MediaAssets` schema, `[JsonIgnore]` secret keys, and `cdn:{guid}` pointers in document tables | Shared internal Edge Media CDN (`cdn.example.com`) for storing and serving binary files |
| Upload gatekeeper (default `private`, allow/block-list, `POST <100 MB`, `presigned URL >100 MB`) | Issues `CdnId` + `CdnAccessKey` on upload and enforces `expires` + `sig` (`403` on tamper/expiry) |
| Dual delivery modes: Proxy Stream & HMAC-SHA256 Signed URL (fixed 10m UTC TTL) | SQL Server for metadata, pointers, backend-only keys, and audit logs |
| Audit logging, read-only `--storage-audit` CLI flag, and stateless Docker image builds | Container host running stateless API containers (recreating containers never loses files) |

## Read-Only Storage Audit Output (Sample)

```text
$ dotnet API.dll --storage-audit
Database: jobportal-qas | Server: SQL Server (QAS)

Table                      StorageType     Count     SizeMB
------------------------------------------------------------
CompanyDocuments           cdn                 3       0.00
UserProfileDocuments       cdn                 1       0.00

MediaAssets Status   IsPublic      Count
----------------------------------------
active               False             4
deleted              False             1

Storage audit completed (read-only).
```

## Sanitized Code Samples (Mapped to the 6-Scene Story)

Interfaces such as `IAssetStore` and `ICdnClient` are left abstract on purpose, so no internal implementation is exposed.

| Story Scene | Focus | Sample File |
|---|---|---|
| `01` · Problem | Legacy state: PDFs stored directly in SQL Server (`varbinary(max)`) | *(Legacy state, no sample)* |
| `02` · Guard | Default `private` + extension/MIME block-list + `[JsonIgnore]` | [`samples/ProxyStreamSample.cs`](samples/ProxyStreamSample.cs) |
| `03` · CDN | `POST <100 MB`, `presigned URL >100 MB`, `cdn:{guid}` pointers | [`samples/EndpointsSample.cs`](samples/EndpointsSample.cs) |
| `04` · Stream | `GET /api/files/{id}` proxy (`ResponseHeadersRead` + `RegisterForDispose`) | [`samples/ProxyStreamSample.cs`](samples/ProxyStreamSample.cs) · [`samples/EndpointsSample.cs`](samples/EndpointsSample.cs) |
| `05` · Sign | Fixed 10-minute UTC HMAC-SHA256 Signed URL (`?mode=url`, private only) | [`samples/HmacSignedUrlSample.cs`](samples/HmacSignedUrlSample.cs) · [`samples/EndpointsSample.cs`](samples/EndpointsSample.cs) |
| `06` · Audit | Read-only `--storage-audit` CLI flag & `Program.cs` startup hook | [`samples/StorageAuditSample.cs`](samples/StorageAuditSample.cs) · [`samples/EndpointsSample.cs`](samples/EndpointsSample.cs) |

## Stack

`C#` · `.NET 10` · `React` · `TypeScript` · `SQL Server` · `HMAC-SHA256` · `HTTP Streaming` · `Docker`
