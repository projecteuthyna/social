# The Social Desk's pages: built from src/desk with the design system's tokens and fonts.
FROM node:22-slim AS desk
WORKDIR /src
COPY src/desk/package.json src/desk/package-lock.json src/desk/
RUN cd src/desk && npm ci
COPY design-system/ design-system/
COPY src/desk/ src/desk/
RUN cd src/desk && npm run check && npm run build -- --out /desk

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Social/Social.csproj src/Social/
# For linux-x64 only: the embedding model's runtime ships a native library for every platform.
RUN dotnet restore src/Social/Social.csproj -r linux-x64
COPY src/ src/
RUN dotnet publish src/Social/Social.csproj -c Release -r linux-x64 --self-contained false -o /app --no-restore
# The embedding model that scores the feed's posts: fetched from one commit and checked by hash.
COPY scripts/fetch-model.sh scripts/
RUN scripts/fetch-model.sh /app/model

# Chiseled: no shell or package manager, and it runs as a non-root user.
# ASP.NET Core listens on 8080, which the Container App's ingress targets.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /app .
COPY --from=desk /desk wwwroot/desk

# The commit the image was built from, reported by /healthz.
ARG VERSION=dev
ENV VERSION=$VERSION

EXPOSE 8080
ENTRYPOINT ["dotnet", "Social.dll"]
