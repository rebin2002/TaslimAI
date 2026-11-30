# Isolated PDF extraction worker

The .NET 8 service processes PDFs on Taslim’s private network. `POST /v1/extract` accepts raw `application/pdf` bytes and returns the existing extraction result fields (`status`, `extractedText`, `extractedTextLength`, `metadataJson`, `failureCode`). Parser details are never included. Malformed or timed-out PDFs use `EXTRACTION_FAILED`; empty extraction uses `EXTRACTION_EMPTY`.

The worker stages at most the current **25 MiB** upload ceiling. Each parse runs in a new child process. On timeout or caller cancellation, the supervisor calls `Process.Kill(entireProcessTree: true)`, waits for the child to exit, drains its output, removes its staged file, and only then releases the bounded concurrency permit. A killed parser therefore cannot keep consuming CPU after the request has failed.

## Required OS/container boundary

A process boundary alone does not limit memory. Run this service as a dedicated, private container with a finite cgroup memory limit, so the worker host and every parser child share an OS-enforced memory budget. The readiness endpoint returns 503 and extraction fails closed when no finite cgroup v1/v2 memory limit is visible. If the container reaches its cgroup limit, the runtime may kill the worker; the deployment orchestrator must restart it and keep the API isolated from that cgroup.

Example only (values below are **candidates**, not calibrated production settings):

```sh
# Create/use a private container network first; do not publish this unauthenticated internal API publicly.
docker run --rm --name taslim-pdf-worker \
  --network taslim-internal \
  --read-only \
  --tmpfs /tmp:rw,noexec,nosuid,size=128m \
  --memory=512m --memory-swap=512m --cpus=1 --pids-limit=32 \
  -e PDF_WORKER_TIMEOUT_MS=10000 \
  -e PDF_WORKER_MAX_CONCURRENCY=2 \
  taslim-pdf-extraction-worker:local
```

The candidate values are: 10 seconds per request including input transfer, two concurrent parser children, and 512 MiB for the container memory limit. The 512 MiB value belongs to the OS/container runtime, not a .NET allocation check. None of these values is presented as staging-calibrated; calibrate them on staging against representative benign PDFs before promoting deployment configuration. The software bounds accepted input at 25 MiB, extracted output at 80,000 characters by default, timeout at 100–600,000 ms, and concurrency at 1–8.

`GET /health/live` checks process liveness. `GET /health/ready` exposes the observed cgroup memory limit and the candidate timeout/concurrency values; it refuses readiness if there is no finite OS limit. The worker accepts traffic only on the private service network in this design. Start a finite-memory worker there and verify readiness before configuring the API with `PdfExtractionWorker__Enabled=true` and its service origin in `PdfExtractionWorker__BaseAddress`. The API posts the document bytes to `/v1/extract` without cookies or credentials. `PdfExtractionWorker__TimeoutMilliseconds` sets the API budget from input readback through response validation. Explicitly enabled mode fails extraction if the worker is unavailable. The default uses the existing in-process PDF parser. Coordinate staging calibration and authorization review before enabling this setting in production.

## Local deterministic process tests

From the repository root:

```sh
dotnet run --project apps/pdf-extraction-worker/tests/Taslim.PdfExtractionWorker.ProcessHarness.csproj --configuration Release
```

The harness uses only in-memory/file-backed synthetic PDF fixtures and local child processes. It covers a valid 1,394,606-byte PDF (~1.33 MiB), a valid 26,213,376-byte PDF (25 MiB minus 1 KiB), a benign malformed fixture, and a controllably blocked fake child with a descendant process. It verifies the full process tree is gone after timeout, the sole capacity slot is released, and a later valid PDF still extracts. No provider, network service, production data, attack corpus, or staging configuration is used.
