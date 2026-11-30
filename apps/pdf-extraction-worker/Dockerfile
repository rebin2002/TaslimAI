FROM mcr.microsoft.com/dotnet/sdk:8.0@sha256:78235e09001f52b6592c458ac010775ebac6725422e80cd0c1650590f67b2743 AS build
WORKDIR /src
COPY Taslim.PdfExtractionWorker.csproj ./
RUN dotnet restore Taslim.PdfExtractionWorker.csproj
COPY . ./
RUN dotnet publish Taslim.PdfExtractionWorker.csproj --configuration Release --output /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0@sha256:2f202e1169ec507bdc07007cf68c14d0ff3a098110b17c460a60185e1f36a9d1 AS runtime
WORKDIR /app
COPY --from=build /out ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["dotnet", "Taslim.PdfExtractionWorker.dll"]
