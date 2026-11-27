---
출처: R01-R15, D01_01, D01_02, D01_03, D01_04
상태: 남음
---

# T01_03 샘플 설정과 ReadMe

## 읽을 것

- 요구사항: `R01-R15`
- 수용 기준: `R01-A19`
- 결정: `D01_01`(단가 다섯 종류와 단위, 비용은 추정값이고 반영하지 않는 요금을 ReadMe에 적음), `D01_02`(집계 대상 요청과 "끝까지 받음"), `D01_03`(주기 1 이상과 경로 없이 쓰는 주소), `D01_04`(전송 실패와 정상 종료 대기)
- 계약: `C01-E1`, `C01-E2`, `C01-I1`, `C01-I2`
- 스펙 "범위 밖"의 청구액과 같은 비용 줄(반영하지 않는 요금 목록)
- 앞 태스크: `T01_01`, `T01_02`. 설정 이름과 동작이 코드에 들어간 뒤 한다.

## 고칠 파일

- `src/Biz.Bizadm.ModelRouter.Server/Configuration.sample.yml`: 최상위 `Telemetry` 절(주석으로 각 항목의 뜻)과, 모델 하나 이상에 `Pricing` 예를 더한다.
- `ReadMe.md`: "설정" 절의 YAML 예와 설정 표에 항목을 더하고, 사용량 지표 전송을 설명하는 절을 더한다.
- `tests/Biz.Bizadm.ModelRouter.Tests/ProviderSupportTests.cs`: 기존 `SampleConfiguration_DeserializesAndValidates`에 새 항목이 읽혔는지 확인하는 단언을 더한다.
- `docs/feature/telemetry/R01_사용량_지표_전송/R01_사용량_지표_전송.md`: "파일" 절에 `src/Biz.Bizadm.ModelRouter.Server/Configuration.sample.yml`과 `ReadMe.md`를 더한다(검증 뒤 문서 맞춤).

## 할 일

### 단계 1: 샘플 설정
- `Configuration.sample.yml`에 다음을 더한다(`C01-I1`, `C01-E1`).
  - `Telemetry:` 절. `Endpoint: "http://127.0.0.1:5080"`(경로 없이 쓰며 시스템이 `/v1/metrics`를 붙인다는 주석), `ExportIntervalSeconds: 60`(1 이상, 생략 시 60이라는 주석), 절을 지우면 지표를 보내지 않는다는 주석.
  - `anthropic` 공급자의 `claude-sonnet-5-5`에 `Pricing:` 예. `Input`, `Output`, `CacheRead`, `CacheCreation5m`, `CacheCreation1h` 다섯 필드에 값을 넣고, 단위가 100만 토큰당 USD이며 값은 예시이므로 공급자 가격표로 바꾸라는 주석. 값이 없는 필드는 0으로 본다는 것과 `Pricing`이 없는 모델은 비용을 보내지 않는다는 주석.

확인: `ProviderSupportTests#SampleConfiguration_DeserializesAndValidates`가 통과하고, 단계 3의 단언(`Telemetry.Endpoint`가 비어 있지 않음, `claude-sonnet-5-5`의 `Pricing`이 null이 아님)이 통과한다.

### 단계 2: ReadMe
- "설정" 절 YAML 예에 `Telemetry` 절과 `Pricing` 예를 넣는다.
- 설정 표에 줄을 더한다: `Telemetry`, `Telemetry.Endpoint`(http·https 절대 URI, 경로 없이, `/v1/metrics`를 붙임, 없으면 보내지 않음), `Telemetry.ExportIntervalSeconds`(초, 1 이상, 기본 60), `Models[].Pricing`, `Models[].Pricing.Input`, `Models[].Pricing.Output`, `Models[].Pricing.CacheRead`, `Models[].Pricing.CacheCreation5m`, `Models[].Pricing.CacheCreation1h`(각 100만 토큰당 USD, 0 이상, 생략 시 0. 표에는 줄마다 이 이름 그대로 쓴다).
- "사용량 지표 전송" 절(새 `###` 절, "설정" 절 안)에 다음을 적는다.
  - 받는 쪽: Biz.Bizadm.ClaudeTokenUsage가 OTLP/HTTP로 받는다. 지표 이름 `claude_code.token.usage`(토큰 수), `claude_code.cost.usage`(USD), 시간성 델타.
  - ClaudeTokenUsage 쪽에서 보이는 모양: 사용자(`user.id`)는 요청 본문의 `user`(OpenAI 형식) 또는 `metadata.user_id`(Anthropic 형식), 없으면 연결의 원격 IP 주소. 모델(`model`)은 설정의 `Models[].Name`(effort 접미사와 `UpstreamModel`이 아님). 토큰 종류(`type`)는 `input`(캐시와 무관한 입력), `output`, `cacheRead`, `cacheCreation`.
  - 보내는 요청과 보내지 않는 요청: upstream 응답을 끝까지 받았고 사용량이 들어 있는 요청만 보낸다. 끝까지 받았는지는 upstream 쪽에서 정하며 클라이언트가 받은 응답과는 상관없다. 그래서 사용량이 든 미완료 응답은 ModelRouter가 클라이언트에게 오류로 돌려줘도 보낸다. upstream이 끝 표시 전에 끊긴 스트림, upstream이 오류로 끝낸 응답(오류 이벤트로 끝난 스트림, 본문 상태가 실패인 응답), 사용량이 없는 응답, `/v1/messages/count_tokens`는 보내지 않는다.
  - 비용: 설정한 단가로 계산한 추정값이다. 프롬프트 길이에 따라 달라지는 단가(긴 문맥 요금), 배치 할인, 빠른 모드·지역 지정 가산, 웹 검색 같은 요청 단위 요금은 반영하지 않는다(스펙 "범위 밖", `D01_01`). 캐시 생성은 5분 보관과 1시간 보관 단가를 따로 적용한다.
  - 전송이 실패하면 서버 로그에 남고, 클라이언트 응답에는 영향이 없다. 정상 종료 때 남은 지표를 보낸다. 받는 서버가 5초 안에 응답하지 않으면 기다리지 않고 끝나며, 그 지표는 버린다.

확인: "검증 방법" 표의 `R01-A19` 실행 행대로 ReadMe를 읽어 항목이 모두 있는지 본다.

### 단계 3: 샘플 설정 테스트
- `SampleConfiguration_DeserializesAndValidates`에 `configuration.Telemetry?.Endpoint`가 비어 있지 않다는 단언과 `claude-sonnet-5-5`의 `Pricing`이 null이 아니라는 단언을 더한다.

확인: `dotnet test --filter FullyQualifiedName~ProviderSupportTests`가 통과한다.

### 단계 4: 문서 맞춤
- 스펙 "파일" 절을 맞춘다(4절 검증 뒤).

확인: 스펙 "파일" 절에 `Configuration.sample.yml`과 `ReadMe.md`가 있다.

## 위험

- 샘플 설정의 `Telemetry.Endpoint`가 실제로 열린 주소가 아니어도 기동은 된다. 샘플을 그대로 쓰면 전송 실패 로그가 주기마다 남는다. 주석으로 받는 서버 주소로 바꾸라고 적어 알린다.

## 검증 방법

| 수용 기준 | 종류 | 대상 | 전제 | 순서 | 기대 결과 |
| --- | --- | --- | --- | --- | --- |
| `R01-A19` | 단위 테스트 | `ProviderSupportTests#SampleConfiguration_DeserializesAndValidates` | 없음 | `dotnet test --filter FullyQualifiedName~ProviderSupportTests` | 통과. 샘플 설정에서 `Telemetry.Endpoint`와 `claude-sonnet-5-5`의 `Pricing`이 읽힌다 |
| `R01-A19` | 실행 | `ReadMe.md` "설정" 절과 "사용량 지표 전송" 절 | 없음 | 1. `Select-String -Path ReadMe.md -Pattern 'Telemetry.Endpoint','Telemetry.ExportIntervalSeconds','Pricing.CacheCreation1h','claude_code.token.usage','user.id','cacheCreation','추정값','긴 문맥'` 2. 나온 줄을 읽어 각 항목의 뜻과 단위가 있는지 본다 | 여덟 검색어가 모두 한 번 이상 나오고, 그 줄에 각각 주소 형식과 `/v1/metrics`를 붙인다는 것, 주기의 단위(초)와 기본값, 단가 단위(100만 토큰당 USD), 사용자·모델·토큰 종류의 뜻, 추정값이라는 것과 반영하지 않는 요금 넷(긴 문맥 요금, 배치 할인, 빠른 모드·지역 지정 가산, 요청 단위 요금)이 적혀 있다 |

## 원칙 점검

- 적용 규칙: MCP `workflow/spec-driven.md`, `workflow/repository-content.md`(샘플 설정과 ReadMe에 실제 주소·키·개인정보를 쓰지 않음. 예시 주소는 `127.0.0.1`), `dotnet/kms-config-secrets.md`(새 항목은 보안정보가 아니라 암호화 대상에 넣지 않음), 전역 `language-preference.md`(ReadMe는 저장소 관례대로 한국어).
- 충돌: 없음
