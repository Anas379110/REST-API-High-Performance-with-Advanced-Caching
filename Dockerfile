FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/HighPerf.Api/HighPerf.Api.csproj src/HighPerf.Api/
RUN dotnet restore src/HighPerf.Api/HighPerf.Api.csproj
COPY src/ src/
RUN dotnet publish src/HighPerf.Api/HighPerf.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:${PORT:-8080}
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "HighPerf.Api.dll"]
