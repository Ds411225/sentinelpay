# Um build para os 4 serviços; cada serviço é um target de runtime (imagem aspnet, usuário não-root)
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ src/
COPY policies/ policies/
RUN dotnet restore src/SentinelPay.PaymentsApi && dotnet restore src/SentinelPay.FraudWorker \
 && dotnet restore src/SentinelPay.LedgerWorker && dotnet restore src/SentinelPay.FraudMcp
RUN dotnet publish src/SentinelPay.PaymentsApi -c Release --no-restore -o /out/payments-api \
 && dotnet publish src/SentinelPay.FraudWorker -c Release --no-restore -o /out/fraud-worker \
 && dotnet publish src/SentinelPay.LedgerWorker -c Release --no-restore -o /out/ledger-worker \
 && dotnet publish src/SentinelPay.FraudMcp -c Release --no-restore -o /out/fraud-mcp

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics=0
# aplica os patches de segurança do Debian publicados depois da imagem base
RUN apt-get update && apt-get upgrade -y --no-install-recommends && rm -rf /var/lib/apt/lists/*
USER $APP_UID
EXPOSE 8080

FROM runtime AS payments-api
COPY --from=build /out/payments-api .
ENTRYPOINT ["dotnet", "SentinelPay.PaymentsApi.dll"]

FROM runtime AS fraud-worker
COPY --from=build /out/fraud-worker .
ENTRYPOINT ["dotnet", "SentinelPay.FraudWorker.dll"]

FROM runtime AS ledger-worker
COPY --from=build /out/ledger-worker .
ENTRYPOINT ["dotnet", "SentinelPay.LedgerWorker.dll"]

FROM runtime AS fraud-mcp
COPY --from=build /out/fraud-mcp .
ENTRYPOINT ["dotnet", "SentinelPay.FraudMcp.dll"]
