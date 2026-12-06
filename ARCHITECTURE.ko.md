# Unity Gaming Services Local Mock 아키텍처

[English](README.md) | [한국어](README.ko.md) | [Architecture](ARCHITECTURE.md) | [아키텍처](ARCHITECTURE.ko.md)

로컬 Cloud Code 레지스트리와 Cloud Save fixture를 위한 루프백 전용 .NET 8 개발 서버.

## 설계 원칙

작고 독립적인 재사용 단위, 명시적인 계약과 경계, 단방향 의존성, 호스트 소유의 상태 및 부작용을 우선한다. 라이브러리는 호스트의 도메인 규칙이나 운영 인프라를 대신 소유하지 않는다. 각 책임은 실제 코드의 계약과 테스트로 확인한다.

## 구성과 책임

- Program/CloudCodeRoutes: HTTP·토큰 경계
- ModuleRegistry: 프로젝트·모듈·함수 식별
- CloudSaveStore: 로컬 저장.

## 데이터 흐름

~~~text
로컬 클라이언트 → 루프백 API → 레지스트리·핸들러 → Cloud Save 저장소
~~~

## 경계와 제약

운영 UGS 또는 인증 시스템이 아니다. 합성 데이터에 한정하고 실제 공급자 호환성을 별도 검증한다.

## 검증

~~~sh
dotnet build UnityGamingServicesLocalMock.csproj
~~~

실행 결과가 확인되기 전에는 테스트 통과나 성능을 보장하지 않는다.

## 라이선스

[MIT](LICENSE) · BOILED (보일드) / hoony5. 제3자 권리 고지는 별도로 적용된다.
