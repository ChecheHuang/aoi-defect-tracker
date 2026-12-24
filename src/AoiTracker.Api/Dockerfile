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
# 先建好影像與收件夾的資料夾並交給執行身分：空的 named volume 第一次掛上時會沿用這個擁有者，
# 不然 volume 根目錄是 root 的，非 root 的 API 寫不進去
RUN mkdir -p /data/images /data/inbox && chown $APP_UID /data/images /data/inbox
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AoiTracker.Api.dll"]
