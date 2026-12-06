# Unity Gaming Services Local Mock

[English](README.md) | [한국어](README.ko.md) | [Architecture](ARCHITECTURE.md) | [아키텍처](ARCHITECTURE.ko.md)

Loopback-only .NET 8 development server for local Cloud Code registry and Cloud Save fixtures.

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


## Local run

Requires .NET 8 SDK. The default listener is loopback-only at 127.0.0.1:5055. Local tokens are not production authentication.

~~~sh
dotnet run --project UnityGamingServicesLocalMock.csproj
~~~

~~~powershell
powershell -NoProfile -File Smoke.ps1
~~~
