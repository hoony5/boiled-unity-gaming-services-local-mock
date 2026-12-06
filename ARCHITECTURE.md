# Unity Gaming Services Local Mock Architecture

[English](README.md) | [한국어](README.ko.md) | [Architecture](ARCHITECTURE.md) | [아키텍처](ARCHITECTURE.ko.md)

Loopback-only .NET 8 development server for local Cloud Code registry and Cloud Save fixtures.

## Design principles

BOILED libraries favor small reusable units, explicit contracts and boundaries, one-way dependencies, and host-owned state and effects. Libraries do not take ownership of host business rules or production infrastructure. Each responsibility is validated against source contracts and tests.

## Components and responsibilities

- Program/CloudCodeRoutes: HTTP and token boundary
- ModuleRegistry: project/module/function identity
- CloudSaveStore: local persistence.

## Data flow

~~~text
Local client → loopback API → registry / handler → Cloud Save store
~~~

## Boundaries and limitations

Not a production UGS service or authentication system. Use synthetic data and validate actual provider compatibility separately.

## Verification

~~~sh
dotnet build UnityGamingServicesLocalMock.csproj
~~~

Passing status and performance claims require actual execution evidence.

## License

[MIT](LICENSE) · BOILED / hoony5. Third-party notices remain applicable.
