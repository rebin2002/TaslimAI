# Isolated PDF extraction worker

The .NET 8 service processes PDFs on Taslim’s private network. `POST /v1/extract` accepts raw `application/pdf` bytes and returns the existing extraction result fields (`status`, `extractedText`, `extractedTextLength`, `metadataJson`, `failureCode`). Parser details are never included. Malformed or timed-out PDFs use `EXTRACTION_FAILED`; empty extraction uses `EXTRACTION_EMPTY`.

The worker stages at most the current **25 MiB** upload ceiling. Each parse runs in a new child process. On timeout or caller cancellation, the supervisor calls `Process.Kill(entireProcessTree: true)`, waits for the child to exit, drains its output, removes its staged file, and only then releases the bounded concurrency permit. A killed parser therefore cannot keep consuming CPU after the request has failed.

## Required OS/container boundary

A process boundary alone does not limit memory. Run this service as a dedicated, private container with a finite cgroup memory limit, so the worker host and every parser child share an OS-enforced memory budget. The readiness endpoint returns 503 and extraction fails closed when no finite cgroup v1/v2 memory limit is visible. If the container reaches its cgroup limit, the runtime may kill the worker; the deployment orchestrator must restart it and keep the API isolated from that cgroup.

## Staged configuration

Run one parser per worker with a 10,000 ms worker deadline and a 20,000 ms API deadline. Apply the 512 MiB memory limit to the worker container so it covers both the service and the parser child. The API uses its existing in-process parser until explicitly enabled.

```sh
docker run --detach --name taslim-pdf-worker --restart unless-stopped \
  --network taslim-internal \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,size=128m \
  --memory=512m --memory-swap=512m --cpus=1 --pids-limit=32 \
  -e PDF_WORKER_TIMEOUT_MS=10000 \
  -e PDF_WORKER_MAX_CONCURRENCY=1 \
  taslim-pdf-extraction-worker:local
```

Use a private network shared with the API. The worker accepts unauthenticated internal requests and the command leaves its port unpublished. Before enabling extraction, check `GET /health/ready` from the API network. It should return a 536,870,912-byte memory limit, a 10,000 ms timeout and concurrency one. `GET /health/live` reports process liveness.

Set these variables on the API after the private worker is ready. The service name below assumes the Docker network in the example.

```dotenv
PdfExtractionWorker__Enabled=true
PdfExtractionWorker__BaseAddress=http://taslim-pdf-worker:8080
PdfExtractionWorker__TimeoutMilliseconds=20000
```

The worker queues up to seven waiting requests in arrival order for up to five seconds. Waiting requests start reading their PDF only after acquiring a parser slot. When the queue fills or the wait expires, the upload API returns HTTP 503 with `PDF_EXTRACTION_BUSY` and a `Retry-After` header. The caller can retry the upload. The API budget covers input readback, transfer, the queue, and validation of the worker's response. An unavailable private worker results in failed extraction when the integration is enabled. Each worker accepts PDFs up to 25 MiB and returns up to 80,000 characters by default.

On one hosted Linux runner with one CPU allocated to the worker, the signed-in browser uploaded a 1,394,606-byte diagram in 813 ms and a 26,213,376-byte PDF in 5,599 ms. Both produced extracted text. The grounded Chat answer matched the randomized diagram. Highest sampled worker memory was 57.9 MiB and 83.5 MiB, respectively. A 4,096-byte controlled timeout returned a clear failure in 10,355 ms, stopped the parser and its child, and released the slot for the next valid upload. These single-upload measurements describe this host and workload. Measure concurrent demand and representative documents on the deployment host before increasing concurrency or changing its resource limits. [Hosted signed-in staging evidence](https://github.com/rebin2002/TaslimAI/actions/runs/46382932387/job/141726130009)

## Local deterministic process tests

From the repository root:

```sh
dotnet run --project apps/pdf-extraction-worker/tests/Taslim.PdfExtractionWorker.ProcessHarness.csproj --configuration Release
```

The harness uses only in-memory/file-backed synthetic PDF fixtures and local child processes. It covers a valid 1,394,606-byte PDF (~1.33 MiB), a valid 26,213,376-byte PDF (25 MiB minus 1 KiB), a benign malformed fixture, and a controllably blocked fake child with a descendant process. It verifies the full process tree is gone after timeout, the sole capacity slot is released, and a later valid PDF still extracts. No provider, network service, production data, attack corpus, or staging configuration is used.
