# Private Movie Storage Qualification Runner

This package is an opt-in storage acceptance runner only. It does not change the API or Web product sources, product authorization, provider configuration, admission behavior, or public routing. It runs the compiled ASP.NET API on loopback, then drives it over HTTP with the API's normal registration, CSRF, login, logout, and session-revocation endpoints.

## Railway service setup

Use the qualification branch `qualification/965-1073-private-movie-20261203`. Keep the Railway service private and do not attach a public domain. Set the service's Dockerfile path to:

```text
qualification/private-movie-storage/Dockerfile
```

Set the build context/root directory to the repository root (`.`), because the Docker build needs both `apps/api` and `qualification/private-movie-storage`. Configure the Railway health-check path as `/qualification/ready`; it returns `503` until every check and cleanup succeeds, `200` only after a full pass, and remains `503` after any failure. The listener is reachable through the service's private network. This package does not create or configure a Railway service, deployment, health check, or domain.

The runner creates a new PostgreSQL cluster inside its own container on each boot. The API's `ConnectionStrings__Postgres` is forcibly set to that loopback-only database, `DATABASE_URL` is removed, migrations are applied, and the database directory is destroyed when the container stops. Do not link or configure a Railway database for this qualification service.

Add the following service variables as Railway references to the bucket resource named `movie-private-staging-965-1073` in the `recovery-staging` environment. These are references, not literal credential values:

```text
Files__StorageProvider=S3Compatible
Files__S3Endpoint=${{movie-private-staging-965-1073.ENDPOINT}}
Files__S3Region=${{movie-private-staging-965-1073.REGION}}
Files__S3Bucket=${{movie-private-staging-965-1073.BUCKET}}
Files__S3AccessKey=${{movie-private-staging-965-1073.ACCESS_KEY_ID}}
Files__S3SecretKey=${{movie-private-staging-965-1073.SECRET_ACCESS_KEY}}
```

The bucket variable names and `${{resource.VARIABLE}}` syntax follow Railway's public [Storage Buckets](https://docs.railway.com/storage-buckets) and [Using Variables](https://docs.railway.com/variables) documentation.

The runner fails closed if these values do not configure the real `S3CompatibleFileStorageService`. It does not fall back to local storage, a fake S3 client, a signed URL, or another provider. The API uses the same bucket references for the actual private-asset HTTP readback. Output is one aggregate `PASS`/`FAIL` line with check counts and the SHA-256 digest of the synthetic MP4. It does not print bucket values, credentials, storage keys, URLs, cookies, user/workspace rows, or response bodies.

## What it exercises

The run registers two distinct synthetic accounts through the normal CSRF-protected API flow and verifies their personal workspaces differ. It creates a Full Movie project, scene, and shot through Movie Studio routes. It stores a small real synthetic MP4 through `S3CompatibleFileStorageService` and persists linked `StoredFile`, `Asset`, and ready `MovieClip` records in the disposable PostgreSQL database.

The owner's authenticated Movie project route must expose the clip's asset reference without any storage-key field. The owner must receive byte-for-byte identical `video/mp4` data from `/api/assets/{assetId}/download?inline=true`. A different workspace and an anonymous client must not read the Movie project or asset bytes. Every denied response's body and headers are checked for plain, URI-escaped, JSON-escaped, or base64 key forms, storage-key field names, and full or partial raw/base64 MP4 bytes. A second login to the same account must lose access after the current session revokes other sessions, while the current session remains able to read the Movie and exact asset bytes. The run then signs that client out, signs it into the other synthetic account, and verifies the first account's Movie and asset are not visible after the switch.

The runner checks that the S3 object exists immediately after upload and again directly before cleanup. It then deletes the object and checks that it is absent. These cleanup checks run in a `finally` path after both assertion failures and thrown errors; an unsuccessful delete or final absence check keeps readiness at `503`.

## Addressing-style limitation

The product implementation at this qualification commit configures the AWS S3 client with `ForcePathStyle = true` in `apps/api/Files/S3CompatibleFileStorageService.cs` and has no option to turn it off. Railway's public [Storage Buckets documentation](https://docs.railway.com/storage-buckets) describes the current URL style as virtual-hosted, with the bucket in the hostname; it notes that some buckets created before that change may need path-style URLs. The existing adapter therefore cannot emit Railway's documented virtual-host-style request shape. This runner does not alter the adapter or claim to have tested the provisioned bucket. The real storage assertions will determine whether that bucket accepts the adapter's path-style requests; if it does not, the runner fails and readiness stays `503`. Resolving that requires a product storage-client change or a bucket configuration that accepts path-style addressing, neither of which this qualification-only change makes.

## Local disposable test

A local test can use a throwaway S3-compatible server such as MinIO or Moto with a disposable bucket and test-only credentials. Use a trusted local HTTPS certificate because the product S3 configuration requires HTTPS and disables plain HTTP. Run the API with `ASPNETCORE_ENVIRONMENT=Qualification`, `Database__ApplyMigrations=true`, and a throwaway PostgreSQL database. Set the five `Files__S3*` values to that local service and set `Files__StorageProvider=S3Compatible`; do not use Railway environment references or credentials for this local test. Start the compiled API on `http://127.0.0.1:5187`, then run `dotnet Taslim.PrivateMovieQualification.dll` with `PORT` set to a local free port. Poll `/qualification/ready` on that port.

The local Moto run validated the product's path-style request flow only. It cannot establish compatibility with the Railway bucket or its endpoint.
