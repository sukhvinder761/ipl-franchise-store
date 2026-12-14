# Build context: repository root (docker build -f src/IPLStore.Api/Dockerfile .)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first (only project files) so the dependency layer is cached between code changes.
COPY global.json ./
COPY src/IPLStore.Domain/IPLStore.Domain.csproj src/IPLStore.Domain/
COPY src/IPLStore.Application/IPLStore.Application.csproj src/IPLStore.Application/
COPY src/IPLStore.Infrastructure/IPLStore.Infrastructure.csproj src/IPLStore.Infrastructure/
COPY src/IPLStore.Api/IPLStore.Api.csproj src/IPLStore.Api/
RUN dotnet restore src/IPLStore.Api/IPLStore.Api.csproj
COPY src/ src/
RUN dotnet publish src/IPLStore.Api/IPLStore.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# Runtime: ASP.NET image, runs as the built-in non-root "app" user on port 8080.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=1
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "IPLStore.Api.dll"]
