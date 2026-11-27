FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS base
# ML.NET (SSA forecasting) loads MKL, whose libMklImports.so needs libiomp5.so; Debian ships it as LLVM libomp.
USER root
RUN apt-get update && apt-get install -y --no-install-recommends libomp5-14 \
 && ln -s "$(ls /usr/lib/llvm-14/lib/libomp.so.5)" /usr/lib/x86_64-linux-gnu/libiomp5.so \
 && rm -rf /var/lib/apt/lists/*
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["OsitoPolar.Shared.Events/OsitoPolar.Shared.Events.csproj", "OsitoPolar.Shared.Events/"]
COPY ["OsitoPolar.Analytics.Service/Analytics.API/Analytics.API/Analytics.API.csproj", "OsitoPolar.Analytics.Service/Analytics.API/Analytics.API/"]
RUN dotnet restore "OsitoPolar.Analytics.Service/Analytics.API/Analytics.API/Analytics.API.csproj"
COPY OsitoPolar.Shared.Events/ OsitoPolar.Shared.Events/
COPY OsitoPolar.Analytics.Service/Analytics.API/Analytics.API/ OsitoPolar.Analytics.Service/Analytics.API/Analytics.API/
WORKDIR "/src/OsitoPolar.Analytics.Service/Analytics.API/Analytics.API"
RUN dotnet build "Analytics.API.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "Analytics.API.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Analytics.API.dll"]
