FROM mcr.microsoft.com/dotnet/runtime:10.0 AS base
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY . /src
WORKDIR "/src/Cattobot"
RUN dotnet restore "./Cattobot.csproj"
RUN dotnet build "./Cattobot.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Cattobot.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app

RUN apt update
RUN apt install -y --no-install-recommends libsodium23 libsodium-dev libopus0 libopus-dev ffmpeg ca-certificates curl unzip
RUN rm -rf /var/lib/apt/lists/*

RUN curl -L https://github.com/discord/libdave/releases/download/v1.2.2%2Fcpp/libdave-Linux-X64-boringssl.zip -o /usr/libdave.zip
RUN unzip /usr/libdave.zip -d /usr/
RUN rm /usr/libdave.zip

USER $APP_UID

COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Cattobot.dll"]
