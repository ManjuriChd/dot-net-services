FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY PredictiveSearch.Api/PredictiveSearch.Api.csproj PredictiveSearch.Api/
RUN dotnet restore PredictiveSearch.Api/PredictiveSearch.Api.csproj
COPY PredictiveSearch.Api/ PredictiveSearch.Api/
RUN dotnet publish PredictiveSearch.Api/PredictiveSearch.Api.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app/publish ./
ENV PORT=80 \
    ASPNETCORE_HTTP_PORTS=80 \
    ASPNETCORE_URLS=http://0.0.0.0:80 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "PredictiveSearch.Api.dll"]
