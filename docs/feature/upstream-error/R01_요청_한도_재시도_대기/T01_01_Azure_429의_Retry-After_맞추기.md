---
출처: R01-R1, R01-R2, D01_01, D01_02
상태: 끝남
---

# T01_01 Azure 429의 Retry-After 맞추기

## 읽을 것

- 요구사항: `R01-R1`, `R01-R2`
- 수용 기준: `R01-A1`~`R01-A7`
- 결정: `D01_01`, `D01_02`
- 계약: 없음
- 스펙 "지금 동작"(Azure 공급자 경로와 응답 처리 방식의 목록)

## 고칠 파일

- `src/Biz.Bizadm.ModelRouter.Server/Controllers/RateLimitRetryAfter.cs`(새 파일): upstream 응답의 `Retry-After` 값과 지금 시각으로 클라이언트에게 보낼 `Retry-After` 값을 정하는 함수
- `src/Biz.Bizadm.ModelRouter.Server/Controllers/UpstreamResponseWriter.cs`: `WriteHead`·`CopyAsync`가 Azure 공급자인지를 받아, Azure이고 상태가 429이면 `RateLimitRetryAfter`로 정한 값을 쓰고, 아니면 지금처럼 upstream 값을 옮긴다
- `src/Biz.Bizadm.ModelRouter.Server/Controllers/ConvertedResponseWriter.cs`: 두 메서드가 Azure 공급자인지를 받아 `WriteHead`에 넘긴다
- `src/Biz.Bizadm.ModelRouter.Server/Controllers/ChatCompletionsController.cs`, `Controllers/ResponsesController.cs`, `Controllers/MessagesController.cs`: 쓰기 함수를 부르는 모든 곳에서 `route.Provider.Type == ProviderType.AzureFoundry`를 넘긴다
- `src/Biz.Bizadm.ModelRouter.Server/Models/Provider/Azure/Foundry/AzureFoundryChatClient.cs`: `ForwardViaResponsesAsync`가 스트림 시작 전 한도 초과로 새로 만드는 429에, 형식화된 `upstream.Headers.RetryAfter` 대신 upstream `Retry-After` 원문 값(`TryGetValues`)을 그대로 옮긴다
- `tests/Biz.Bizadm.ModelRouter.Tests/RateLimitRetryAfterTests.cs`(새 파일): 수용 기준 시험
- `ReadMe.md`: 47줄의 "`Retry-After` 헤더는 항상 복사"를 Azure 공급자의 429에서는 `R01-R1`·`R01-R2`대로 바꿔 보낸다는 내용으로 고친다(구현 뒤 사실과 달라지는 문장을 맞추는 것이며 새 동작을 정하지 않는다)
- `docs/feature/upstream-error/R01_요청_한도_재시도_대기/R01_요청_한도_재시도_대기.md`: "파일" 절에 `Controllers/RateLimitRetryAfter.cs`와 `ReadMe.md`를 더하고, 검증 뒤 "지금 동작"·상태·"최신 검증"·번호 대장을 맞춘다

## 할 일

### 단계 1: 보낼 값을 정하는 함수 (`R01-R1`, `R01-R2`, `D01_02`)
- `RateLimitRetryAfter`(internal static class)에 upstream 응답 헤더와 지금 시각(`DateTimeOffset`)을 받아 보낼 `Retry-After` 값 목록을 돌려주는 메서드를 둔다.
  - upstream `Retry-After` 값이 정확히 하나이고 숫자만으로 된 값이면 초 값이다. 60보다 작으면 `60`, 아니면 upstream 값을 그대로 돌려준다. 숫자만으로 된 값이 정수형 범위를 넘으면 60 이상이므로 그대로 돌려준다.
  - 값이 정확히 하나이고 숫자만이 아니면 HTTP 날짜로 읽는다(`RetryConditionHeaderValue.TryParse`의 `Date`). 그 날짜에서 지금 시각을 뺀 시간이 60초보다 짧으면(지난 날짜 포함) `60`, 아니면 upstream 값을 그대로 돌려준다.
  - 값이 없거나, 둘 이상이거나, 위 두 가지로 읽을 수 없으면 `60`을 돌려준다.
- 지금 시각은 호출하는 쪽이 응답 머리를 쓰는 때의 `DateTimeOffset.UtcNow`를 넘긴다.

확인: 프로젝트가 빌드된다(`dotnet build Biz.Bizadm.ModelRouter.slnx`, 오류 0).

### 단계 2: 응답 머리에 적용 (`R01-R1`, `R01-R2`, `D01_01`)
- `UpstreamResponseWriter.WriteHead`에 Azure 공급자인지 나타내는 매개변수를 더한다. 그 값이 참이고 upstream 상태가 429이면 `Retry-After`를 단계 1의 값으로 쓰고, 아니면 지금처럼 upstream `Retry-After`를 옮긴다(없으면 쓰지 않음).
- `CopyAsync`, `ConvertedResponseWriter.WriteAnthropicFromOpenAiAsync`·`WriteOpenAiFromAnthropicAsync`가 같은 매개변수를 받아 `WriteHead`에 넘긴다.
- 세 컨트롤러의 모든 호출(`ChatCompletionsController` 2곳, `ResponsesController` 1곳, `MessagesController` 3곳)이 `route.Provider.Type == ProviderType.AzureFoundry`를 넘긴다.
- Responses 우회 스트림에서 시스템이 새로 만드는 429(`AzureFoundryChatClient.ForwardViaResponsesAsync`)는 컨트롤러의 쓰기 함수를 거치므로 단계 1의 값이 적용된다. 다만 지금은 형식화된 `upstream.Headers.RetryAfter`만 옮겨 정수 범위를 넘는 초 값은 버려지고 RFC 1123이 아닌 날짜 값은 글자가 바뀌므로, upstream `Retry-After` 원문 값을 `TryGetValues`로 읽어 `TryAddWithoutValidation`으로 그대로 옮기게 고친다.

확인: 빌드 오류 0, 기존 테스트 전체가 통과한다(`dotnet test Biz.Bizadm.ModelRouter.slnx`, 실패 0).

### 단계 3: 시험 (`R01-A1`~`R01-A7`)
- `RateLimitRetryAfterTests`를 만든다. `EndToEndTests`처럼 TestHost와 가짜 upstream(`HttpMessageHandler`)으로 실제 라우팅을 거친다. 설정에는 다음 공급자와 모델을 둔다.
  - `foundry`(`Type: AzureFoundry`): OpenAI 방식 `gpt-chat`, `ChatToolsMode: BridgeToResponses`·`Effort: medium`인 OpenAI 방식 `gpt-bridge`, Anthropic 방식 `foundry-claude`
  - `anthropic`(`Type: Anthropic`): `claude-sonnet-5-5`
  - `openai`(`Type: OpenAI`): `gpt-openai`
- 아래 "검증 방법" 표의 경우를 테스트 메서드로 만든다(경우가 여럿이면 `DataRow`).

확인: `dotnet test Biz.Bizadm.ModelRouter.slnx --filter "FullyQualifiedName~RateLimitRetryAfterTests"`가 실패 0으로 끝난다.

### 단계 4: ReadMe와 스펙 문서
- `ReadMe.md` 47줄을 고친다.
- 스펙 "파일" 절에 새 파일과 `ReadMe.md`를 더한다.

확인: `git diff -- ReadMe.md`에서 47줄만 바뀌었다.

## 위험

- .NET `HttpResponseHeaders`가 형식에 맞지 않는 `Retry-After`(예: `soon`)를 `TryGetValues`로 돌려주지 않을 수 있다. 그래도 단계 1은 "값 없음"으로 보아 `60`을 돌려주므로 결과는 같다. `R01-A6` 시험이 `60`을 받지 못하면 알 수 있다.
- 날짜 값 시험은 실행 시각에 따라 남은 시간이 달라진다. 지금 시각에서 충분히 떨어진 날짜(20초 뒤, 1시간 뒤, 1시간 전)를 써서 시험 실행 시간이 판정을 바꾸지 않게 한다.

## 검증 방법

모든 행의 순서는 `dotnet test Biz.Bizadm.ModelRouter.slnx --filter "FullyQualifiedName~RateLimitRetryAfterTests"`이고, 전제는 .NET SDK와 저장소 빌드다.

| 수용 기준 | 종류 | 대상 | 전제 | 순서 | 기대 결과 |
| --- | --- | --- | --- | --- | --- |
| `R01-A1` | 단위 테스트 | `RateLimitRetryAfterTests#AzureRoutes_ShortSecondsRetryAfter_IsRaisedTo60` | 가짜 upstream이 429와 `Retry-After: 5`를 돌려준다(Responses 우회 스트림 ③·⑩은 200 SSE에 `response.failed` 한도 초과 이벤트와 `Retry-After: 5`) | 위 명령. 경우는 `DataRow` 10개: ① `/v1/chat/completions` `gpt-chat`(그대로 복사) ② `/v1/chat/completions` `gpt-bridge` 도구 있음·스트림 아님(Responses 우회, upstream 429를 그대로 돌려줌) ③ `/v1/chat/completions` `gpt-bridge` 도구 있음·스트림(스트림 시작 전 한도 초과를 429로) ④ `/v1/responses` `gpt-chat` ⑤ `/v1/messages` `gpt-chat`(프로토콜 변환) ⑥ `/v1/messages` `foundry-claude`(그대로 복사) ⑦ `/v1/messages/count_tokens` `foundry-claude` ⑧ `/v1/chat/completions` `foundry-claude`(프로토콜 변환) ⑨ `/v1/messages` `gpt-bridge` 도구 있음·스트림 아님(프로토콜 변환 + Responses 우회, upstream 429를 변환해 돌려줌) ⑩ `/v1/messages` `gpt-bridge` 도구 있음·스트림(프로토콜 변환 + 스트림 시작 전 한도 초과를 429로) | 10개 모두 상태 429, `Retry-After` 값이 하나이고 `60` |
| `R01-A2` | 단위 테스트 | `RateLimitRetryAfterTests#AzureRoute_ShortDateRetryAfter_IsRaisedTo60` | 가짜 upstream이 429와 날짜 값 `Retry-After`를 돌려준다 | 위 명령. 경우 2개(`DataRow`): 지금+20초, 지금−1시간(RFC 1123 형식). 경로는 ① | 둘 다 `Retry-After` 값이 하나이고 `60` |
| `R01-A3` | 단위 테스트 | `RateLimitRetryAfterTests#AzureRoute_LongRetryAfter_IsKept` | 가짜 upstream이 429와 긴 `Retry-After`를 돌려준다 | 위 명령. 경우 5개(`DataRow`): 경로 ①에서 `60`, `120`, `99999999999999999999`, 지금+1시간 날짜 값, 경로 ③(스트림 시작 전 한도 초과)에서 `99999999999999999999` | 다섯 모두 `Retry-After` 값이 하나이고 upstream 값과 글자 그대로 같다 |
| `R01-A4` | 단위 테스트 | `RateLimitRetryAfterTests#NonAzureRoutes_ShortRetryAfter_IsKept` | 가짜 upstream이 429와 `Retry-After: 5`를 돌려준다 | 위 명령. 경우 2개(`DataRow`): `/v1/messages` `claude-sonnet-5-5`(`Type: Anthropic`), `/v1/chat/completions` `gpt-openai`(`Type: OpenAI`) | 둘 다 상태 429, `Retry-After` 값이 하나이고 `5` |
| `R01-A5` | 단위 테스트 | `RateLimitRetryAfterTests#AzureRoutes_MissingRetryAfter_Is60` | 가짜 upstream이 `Retry-After` 없는 429를 돌려준다(③·⑩은 `Retry-After` 없는 200 SSE 한도 초과) | 위 명령. 경우는 `R01-A1`과 같은 10개 | 10개 모두 상태 429, `Retry-After` 값이 하나이고 `60` |
| `R01-A6` | 단위 테스트 | `RateLimitRetryAfterTests#AzureRoute_UnreadableRetryAfter_Is60` | 가짜 upstream이 429와 읽을 수 없는 `Retry-After`를 `TryAddWithoutValidation`으로 돌려준다 | 위 명령. 경우 3개(`DataRow`): `-5`, `1.5`, `soon`. 경로는 ① | 셋 모두 `Retry-After` 값이 하나이고 `60` |
| `R01-A7` | 단위 테스트 | `RateLimitRetryAfterTests#NonAzureRoutes_MissingRetryAfter_StaysMissing` | 가짜 upstream이 `Retry-After` 없는 429를 돌려준다 | 위 명령. 경우는 `R01-A4`와 같은 2개 | 둘 다 상태 429, 응답에 `Retry-After`가 없다 |

## 원칙 점검

- 적용 규칙: MCP rule `workflow/spec-driven.md`·`spec-driven-documents.md`(태스크 양식, 승인된 항목만 구현), `workflow/code-naming.md`(영어 식별자, 규칙·결정을 대신하는 주석 금지. 저장소 테스트 이름은 영어 관례), `workflow/repository-content.md`(저장소 기준 상대 경로, 비밀 정보 없음), `git/github-issue.md`(커밋에 #4 참조), 전역 규칙 `spec-driven.md`·`explain-need.md`
- 충돌: 없음
