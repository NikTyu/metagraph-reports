FROM node:22-bookworm-slim AS frontend-build
WORKDIR /src
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY frontend/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS demo-build
WORKDIR /src
COPY demo/Metagraph.Demo.csproj demo/
RUN dotnet restore demo/Metagraph.Demo.csproj
COPY demo/ demo/
RUN dotnet publish demo/Metagraph.Demo.csproj --no-restore -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS demo
WORKDIR /app
COPY --from=demo-build /publish .
ENV ASPNETCORE_HTTP_PORTS=5080
EXPOSE 5080
USER app
ENTRYPOINT ["dotnet", "Metagraph.Demo.dll"]

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend-build
WORKDIR /src
COPY backend/Reports.Api.csproj backend/
RUN dotnet restore backend/Reports.Api.csproj
COPY backend/ backend/
COPY --from=frontend-build /src/dist/ backend/wwwroot/
RUN dotnet publish backend/Reports.Api.csproj --no-restore -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS reports
WORKDIR /app
RUN mkdir /data && chown app:app /data
COPY --from=backend-build /publish .
ENV ASPNETCORE_HTTP_PORTS=8080 Reports__Database=/data/reports.db
EXPOSE 8080
VOLUME ["/data"]
USER app
ENTRYPOINT ["dotnet", "Reports.Api.dll"]
