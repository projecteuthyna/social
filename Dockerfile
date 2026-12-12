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

# The commit the image was built from, reported by /healthz.
ARG VERSION=dev
ENV VERSION=$VERSION

EXPOSE 8080
ENTRYPOINT ["dotnet", "Social.dll"]
