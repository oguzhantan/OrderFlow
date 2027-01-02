FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY . .
RUN mkdir -p /app/.payment-ledger /app/state && chown "$APP_UID" /app/.payment-ledger /app/state
USER $APP_UID
ENTRYPOINT ["dotnet"]
