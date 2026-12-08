import { createService } from "./server.ts";

const port = Number(process.env.PORT ?? 8080);
const version = process.env.VERSION ?? "dev";

const server = createService({ version });
server.listen(port, () => {
  console.log(JSON.stringify({ msg: "listening", port, version }));
});

// Container Apps sends SIGTERM before stopping a replica.
for (const signal of ["SIGTERM", "SIGINT"] as const) {
  process.once(signal, () => {
    console.log(JSON.stringify({ msg: "stopping", signal }));
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 10_000).unref();
  });
}
