# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/TicketBooking.Api/TicketBooking.Api.csproj src/TicketBooking.Api/
RUN dotnet restore src/TicketBooking.Api/TicketBooking.Api.csproj
COPY src/ src/
RUN dotnet publish src/TicketBooking.Api/TicketBooking.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TicketBooking.Api.dll"]
