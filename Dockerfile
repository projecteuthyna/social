# The service runs its TypeScript directly: Node strips the types, so there is
# no build step and the image holds the source as committed.
FROM node:24-slim

WORKDIR /app
ENV NODE_ENV=production
COPY package.json package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts && npm cache clean --force
COPY src ./src

# The commit the image was built from, reported by /healthz.
ARG VERSION=dev
ENV VERSION=$VERSION PORT=8080

USER node
EXPOSE 8080
# Node directly, not npm, so SIGTERM reaches the process.
CMD ["node", "src/main.ts"]
