# Base runtime
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS base
WORKDIR /app

# Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

# Copia apenas o arquivo de projeto para restaurar os pacotes (otimização de cache)
# CORREÇÃO: O comentário fica em uma linha separada
COPY ["garius-caepi-loader.csproj", "."]

# Restaura dependências
RUN dotnet restore "./garius-caepi-loader.csproj"

# Copia o restante dos arquivos do projeto
COPY . .

# Build
RUN dotnet build "garius-caepi-loader.csproj" -c $BUILD_CONFIGURATION -o /app/build

# Publish stage
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "garius-caepi-loader.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

# Final stage
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "garius-caepi-loader.dll"]