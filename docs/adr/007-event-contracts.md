# ADR-007: Event contracts in Protobuf, compatibility checked at build time

Status: accepted (2026-11-24)

## Decision
- Contracts live in `contracts/` as Protobuf; every service uses the generated C#.
- CI runs `buf lint` and `buf breaking` against `main`, so an incompatible change fails the pull request.
- Breaking changes go to a new topic version (`.v2`) with a migration period.
- The envelope is in Kafka headers (CloudEvents style); the value is the bare Protobuf message named by `ce_type`.

## Why no schema registry at runtime
All producers and consumers live in this repository and are checked together at build time. A registry earns its
place when other teams or external consumers read the topics; then Apicurio (Confluent-compatible API) is the
choice, and the envelope already carries the type name it needs.
