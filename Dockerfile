# MCM Case Manager: one stateless container (plan.md section 6).
# Everything it needs comes from environment variables; all state is in PostgreSQL.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Mcm.CaseManager.slnx ./
COPY src/ src/
RUN dotnet publish src/Mcm.CaseManager/Mcm.CaseManager.csproj -c Release -o /app

# Chiseled: no shell or package manager, runs as a non-root user. The "extra" variant includes
# ICU and time zone data.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app .
# The cluster's ingress terminates TLS: honor X-Forwarded-Proto/-For so the app sees https
# (HTTPS redirection, HSTS and sign-in redirects). The pod is reachable only through the ingress.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
ENTRYPOINT ["dotnet", "Mcm.CaseManager.dll"]
