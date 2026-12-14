FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/AoiTracker.Domain/AoiTracker.Domain.csproj src/AoiTracker.Domain/
COPY src/AoiTracker.Infrastructure/AoiTracker.Infrastructure.csproj src/AoiTracker.Infrastructure/
COPY src/AoiTracker.Migrations.Oracle/AoiTracker.Migrations.Oracle.csproj src/AoiTracker.Migrations.Oracle/
COPY src/AoiTracker.Migrations.SqlServer/AoiTracker.Migrations.SqlServer.csproj src/AoiTracker.Migrations.SqlServer/
COPY src/AoiTracker.Api/AoiTracker.Api.csproj src/AoiTracker.Api/
RUN dotnet restore src/AoiTracker.Api/AoiTracker.Api.csproj
COPY src/ src/
RUN dotnet publish src/AoiTracker.Api/AoiTracker.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AoiTracker.Api.dll"]
