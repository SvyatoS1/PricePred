# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props PricePred.sln ./
COPY src/Domain/*.csproj src/Domain/
COPY src/Application/*.csproj src/Application/
COPY src/Infrastructure/*.csproj src/Infrastructure/
COPY src/Web/*.csproj src/Web/
RUN dotnet restore src/Web/PricePred.Web.csproj
COPY src/ src/
RUN dotnet publish src/Web/PricePred.Web.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app .
# ONNX model is mounted/copied at deploy time (see docker-compose.yml)
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
# Data Protection key ring (auth cookie, antiforgery, prerender state). Mount a volume here so keys survive container
# re-creation; created now and owned by the runtime user so a named volume inherits writable permissions.
RUN mkdir -p /keys && chown $APP_UID /keys
USER $APP_UID
ENTRYPOINT ["dotnet", "PricePred.Web.dll"]
