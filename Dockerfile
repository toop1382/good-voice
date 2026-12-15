FROM rust:1.85-slim AS builder
WORKDIR /app

# Cache dependency compilation
COPY Server/Cargo.toml ./
RUN mkdir -p src/network && \
    echo "fn main() {}" > src/main.rs && \
    cargo build --release && \
    rm -rf src

COPY Server/src/ src/
RUN touch src/main.rs && cargo test --release && cargo build --release

FROM debian:bookworm-slim AS runtime
WORKDIR /app
COPY --from=builder /app/target/release/goodvoice-server /usr/local/bin/goodvoice-server

EXPOSE 50005/udp
EXPOSE 50006
EXPOSE 50007
EXPOSE 5000

ENTRYPOINT ["goodvoice-server"]
