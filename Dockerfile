FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Andalusia.Api.csproj ./
RUN dotnet restore Andalusia.Api.csproj
COPY Program.cs EmailDelivery.cs appsettings.json ./
RUN dotnet publish Andalusia.Api.csproj --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out/ ./
COPY index.html config.js theme.css /frontend/
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Andalusia.Api.dll"]
