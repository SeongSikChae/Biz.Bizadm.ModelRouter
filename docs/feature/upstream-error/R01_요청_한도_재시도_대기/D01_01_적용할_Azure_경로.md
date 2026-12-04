---
상태: 유효
---

# D01_01 적용할 Azure 경로

## 상황

Azure 공급자(`Type: AzureFoundry`)는 모델마다 OpenAI 방식(`/openai/v1/...`)이나 Anthropic 방식(`Api: Anthropic`, `/anthropic/v1/messages`)으로 upstream에 요청한다. 요청 한도 초과 응답의 재시도 대기를 최소 60초로 맞추는 것을 두 방식 가운데 어느 경로의 응답에 적용할지 정해야 했다.

## 전제

| 전제 | 출처 | 확인 |
| --- | --- | --- |
| Azure 공급자의 모델은 `Api` 값에 따라 OpenAI 방식 또는 Anthropic 방식으로 upstream에 요청한다 | `src/Biz.Bizadm.ModelRouter.Server/Configuration.sample.yml`의 `Providers.foundry.Models[].Api` 주석 | 읽음 |

## 결정

- Azure 공급자의 OpenAI 방식 경로와 Anthropic 방식 경로 모두에 적용한다.

## 이유

- 없음

## 버린 안

- OpenAI 방식 경로에만 적용하고, Anthropic 방식 경로의 429는 Azure가 보낸 `Retry-After`를 그대로 전달하는 안. 에이전트는 Anthropic 공식 TypeScript SDK가 `Retry-After`를 60초 미만일 때만 따르고 그 이상이면 자체 대기(최대 약 8초)를 쓴다는 점(opencode 2.4.0 실행 파일 `opencode-cli.exe`에 들어 있는 SDK 코드의 `retryRequest`, 2026-12-04 읽음)을 들어 이 안을 추천했다.

## 경위

- 없음

## 코드

- `src/Biz.Bizadm.ModelRouter.Server/Controllers/UpstreamResponseWriter.cs`의 `WriteHead`: `isAzureProvider`가 참이고 상태가 429이면 `RateLimitRetryAfter.Resolve` 값을 쓴다. 컨트롤러 세 곳(`ChatCompletionsController`, `ResponsesController`, `MessagesController`)의 모든 쓰기 호출이 `route.Provider.Type == ProviderType.AzureFoundry`를 넘기므로 OpenAI 방식과 Anthropic 방식 경로 모두에 적용된다.
