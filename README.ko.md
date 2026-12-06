# Unity Gaming Services Local Mock

[English](README.md) | [한국어](README.ko.md) | [Architecture](ARCHITECTURE.md) | [아키텍처](ARCHITECTURE.ko.md)

로컬 Cloud Code 레지스트리와 Cloud Save fixture를 위한 루프백 전용 .NET 8 개발 서버.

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


## ?? ??

.NET 8 SDK? ?????. ?? ??? ??? 127.0.0.1:5055?? ??? ?? ???? ????.

~~~sh
dotnet run --project UnityGamingServicesLocalMock.csproj
~~~

~~~powershell
powershell -NoProfile -File Smoke.ps1
~~~
