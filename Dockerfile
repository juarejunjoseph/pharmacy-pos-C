FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy solution and project files for layer caching
COPY Directory.Build.props Directory.Packages.props PharmacyPOS.sln ./
COPY src/POS.Shared/POS.Shared.csproj src/POS.Shared/
COPY src/POS.Data/POS.Data.csproj src/POS.Data/
COPY src/POS.Hardware/POS.Hardware.csproj src/POS.Hardware/
COPY src/POS.WebApp/POS.WebApp.csproj src/POS.WebApp/
COPY src/POS.WebHost/POS.WebHost.csproj src/POS.WebHost/

RUN dotnet restore src/POS.WebHost/POS.WebHost.csproj

COPY src/ src/
RUN dotnet publish src/POS.WebHost/POS.WebHost.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

ENV PHARMACYPOS_DATA_DIR=/data
ENV PHARMACYPOS_PORT=5050
ENV PHARMACYPOS_DEMO_SEED=true
ENV ASPNETCORE_URLS=""

VOLUME ["/data"]
EXPOSE 5050

ENTRYPOINT ["dotnet", "POS.WebHost.dll"]
