FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY VectorTilesApi/VectorTilesApi.csproj VectorTilesApi/
RUN dotnet restore VectorTilesApi/VectorTilesApi.csproj
COPY VectorTilesApi/ VectorTilesApi/
RUN dotnet publish VectorTilesApi/VectorTilesApi.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8090
EXPOSE 8090
COPY --from=build /app/publish .
# A named volume mounted here inherits this ownership, so the non-root app can spool ingest bodies.
RUN mkdir -p /var/spool/geo-api && chown $APP_UID /var/spool/geo-api
USER $APP_UID
ENTRYPOINT ["dotnet", "VectorTilesApi.dll"]
