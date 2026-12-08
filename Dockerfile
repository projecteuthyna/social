FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Social/Social.csproj src/Social/
RUN dotnet restore src/Social/Social.csproj
COPY src/ src/
RUN dotnet publish src/Social/Social.csproj -c Release -o /app --no-restore

# Chiseled: no shell or package manager, and it runs as a non-root user.
# ASP.NET Core listens on 8080, which the Container App's ingress targets.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /app .

# The commit the image was built from, reported by /healthz.
ARG VERSION=dev
ENV VERSION=$VERSION

EXPOSE 8080
ENTRYPOINT ["dotnet", "Social.dll"]
