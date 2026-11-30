FROM taslim-pdf-worker:acceptance

USER 0
COPY --chown=0:0 --chmod=0755 dotnet /app/dotnet
USER 10001:10001

# .NET resolves a child executable beside the parent before consulting PATH.
# Use the published apphost so the test-only parser wrapper is found in /app.
ENTRYPOINT ["/app/Taslim.PdfExtractionWorker"]
