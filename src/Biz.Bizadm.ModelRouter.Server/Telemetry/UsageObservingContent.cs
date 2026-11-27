using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>
    /// upstream 응답 본문을 지나가는 그대로 읽어 사용량과 "끝까지 받음"(C01-E2)을 판정하는 <see cref="HttpContent"/> 감싸개.
    /// 본문 바이트는 바꾸지 않고 헤더(<c>Content-Type</c> 등)를 그대로 옮기므로 클라이언트 응답은 그대로다(R01-R11).
    /// 끝까지 받았고 사용량 객체가 있으면 콜백을 한 번만 부른다. 끝 표시 없이 본문이 끝나거나, 끝 표시 전에 읽는 쪽이 그만두거나
    /// (스트림이나 콘텐츠가 dispose됨), 오류로 끝났으면 부르지 않는다. 누가 끊었는지는 보지 않는다.
    /// </summary>
    public sealed class UsageObservingContent : HttpContent
    {
        private const string EventStreamMediaType = "text/event-stream";

        private readonly HttpContent _inner;
        private readonly UsageObserver _observer;

        public UsageObservingContent(HttpContent inner, UpstreamFormat format, Action<RequestUsage> record)
        {
            ArgumentNullException.ThrowIfNull(inner);
            ArgumentNullException.ThrowIfNull(record);

            _inner = inner;

            bool isStream = string.Equals(
                inner.Headers.ContentType?.MediaType,
                EventStreamMediaType,
                StringComparison.OrdinalIgnoreCase);
            _observer = new UsageObserver(format, isStream, record);

            foreach ((string name, IEnumerable<string> values) in inner.Headers)
                Headers.TryAddWithoutValidation(name, values);
        }

        protected override bool TryComputeLength(out long length)
        {
            long? value = _inner.Headers.ContentLength;
            length = value ?? 0;
            return value.HasValue;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            Stream source = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new ObservingStream(source, _observer);
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => new ObservingStream(_inner.ReadAsStream(cancellationToken), _observer);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            Stream source = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using Stream observing = new ObservingStream(source, _observer);
            await observing.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using Stream observing = new ObservingStream(_inner.ReadAsStream(cancellationToken), _observer);
            observing.CopyTo(stream);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _observer.Close();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>읽는 쪽에 원래 바이트를 그대로 넘기면서 같은 바이트를 해석기에 넘기는 읽기 전용 스트림.</summary>
        private sealed class ObservingStream(Stream inner, UsageObserver observer) : Stream
        {
            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
                => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                int read = inner.Read(buffer);
                Observe(buffer, read);
                return read;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                Observe(buffer.Span, read);
                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    observer.Close();
                    inner.Dispose();
                }
                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                observer.Close();
                await inner.DisposeAsync().ConfigureAwait(false);
                await base.DisposeAsync().ConfigureAwait(false);
            }

            private void Observe(ReadOnlySpan<byte> buffer, int read)
            {
                if (read > 0)
                    observer.Append(buffer[..read]);
                else if (buffer.Length > 0)
                    observer.Complete();
            }
        }

        /// <summary>
        /// 본문 바이트를 받아 형식별로 사용량과 끝 표시를 판정한다. 해석기의 예외는 본문 읽기로 퍼지지 않게 여기서 잡는다(R01-R11).
        /// </summary>
        private sealed class UsageObserver(UpstreamFormat format, bool isStream, Action<RequestUsage> record)
        {
            private readonly MemoryStream _line = new MemoryStream();
            private readonly MemoryStream _body = new MemoryStream();

            private bool _pendingCr;
            private string? _eventName;
            private StringBuilder? _data;
            private JsonObject? _usage;

            // 판정이 끝났다(끝까지 받음을 확정했거나 실패로 확정했거나 해석을 포기했다). 이후 바이트는 보지 않는다.
            private bool _done;
            private bool _closed;
            private bool _recorded;

            public void Append(ReadOnlySpan<byte> bytes)
            {
                if (_done || _closed)
                    return;

                try
                {
                    if (isStream)
                        FeedStream(bytes);
                    else
                        _body.Write(bytes);
                }
                catch (Exception)
                {
                    _done = true;
                }
            }

            /// <summary>본문 끝(<c>Read</c>가 0을 돌려줌)에 닿았다.</summary>
            public void Complete()
            {
                if (_done || _closed)
                    return;

                try
                {
                    if (isStream)
                        CompleteStream();
                    else
                        CompleteBody();
                }
                catch (Exception)
                {
                }
                finally
                {
                    _done = true;
                }
            }

            /// <summary>읽는 쪽이 그만두었다. 끝 표시 전이면 아무것도 기록하지 않는다.</summary>
            public void Close() => _closed = true;

            private void FeedStream(ReadOnlySpan<byte> bytes)
            {
                foreach (byte value in bytes)
                {
                    if (_done)
                        return;

                    if (value == '\r')
                    {
                        EndLine();
                        _pendingCr = true;
                    }
                    else if (value == '\n')
                    {
                        if (_pendingCr)
                            _pendingCr = false;
                        else
                            EndLine();
                    }
                    else
                    {
                        _pendingCr = false;
                        _line.WriteByte(value);
                    }
                }
            }

            private void CompleteStream()
            {
                // 끝 표시 없이 본문이 끝났어도 줄 끝이 없는 마지막 줄과 이벤트는 SseReader처럼 이벤트로 본다.
                if (_line.Length > 0)
                    EndLine();
                if (!_done)
                    DispatchEvent();
            }

            private void EndLine()
            {
                string line = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                _line.SetLength(0);

                if (line.Length == 0)
                {
                    DispatchEvent();
                    return;
                }

                if (line[0] == ':')
                    return;

                int colon = line.IndexOf(':');
                string field = colon < 0 ? line : line[..colon];
                string value = colon < 0 ? string.Empty : line[(colon + 1)..];
                if (value.StartsWith(' '))
                    value = value[1..];

                switch (field)
                {
                    case "event":
                        _eventName = value;
                        break;
                    case "data":
                        if (_data is null)
                            _data = new StringBuilder(value);
                        else
                            _data.Append('\n').Append(value);
                        break;
                }
            }

            private void DispatchEvent()
            {
                string? name = _eventName;
                string? data = _data?.ToString();
                _eventName = null;
                _data = null;

                if (data is not null)
                    HandleEvent(name, data);
            }

            private void HandleEvent(string? eventName, string data)
            {
                if (format == UpstreamFormat.OpenAiChat)
                {
                    HandleOpenAiChatEvent(data);
                    return;
                }

                // JSON이 아닌 data는 그 이벤트만 건너뛴다.
                if (!TryParseObject(data, out JsonObject? root))
                    return;

                string? type = TypeOf(root) ?? eventName;
                if (format == UpstreamFormat.AnthropicMessages)
                    HandleAnthropicEvent(type, root);
                else
                    HandleOpenAiResponsesEvent(type, root);
            }

            private void HandleAnthropicEvent(string? type, JsonObject root)
            {
                switch (type)
                {
                    case "message_start":
                        _usage = RequestUsage.MergeAnthropicStream(_usage, root["message"]?["usage"]);
                        break;
                    case "message_delta":
                        _usage = RequestUsage.MergeAnthropicStream(_usage, root["usage"]);
                        break;
                    case "message_stop":
                        Finish(_usage);
                        break;
                    case "error":
                        _done = true;
                        break;
                }
            }

            private void HandleOpenAiChatEvent(string data)
            {
                if (data.Trim() == "[DONE]")
                {
                    Finish(_usage);
                    return;
                }

                // 조각의 usage가 객체이면 보관한다(나중 값으로 덮어씀). 일반 조각의 "usage": null은 건너뛴다.
                if (TryParseObject(data, out JsonObject? root) && root["usage"] is JsonObject usage)
                    _usage = (JsonObject)usage.DeepClone();
            }

            private void HandleOpenAiResponsesEvent(string? type, JsonObject root)
            {
                switch (type)
                {
                    case "response.completed":
                    case "response.incomplete":
                        Finish(root["response"]?["usage"] as JsonObject);
                        break;
                    case "response.failed":
                    case "error":
                        _done = true;
                        break;
                }
            }

            private void CompleteBody()
            {
                JsonObject? root;
                try
                {
                    root = JsonNode.Parse(_body.GetBuffer().AsSpan(0, (int)_body.Length)) as JsonObject;
                }
                catch (JsonException)
                {
                    return;
                }

                if (root is null)
                    return;

                // responses 형식은 본문 상태가 completed·incomplete일 때만 끝까지 받은 것이다. 없음을 포함한 그 밖의 상태는 아니다.
                if (format == UpstreamFormat.OpenAiResponses && TypeOrNull(root, "status") is not ("completed" or "incomplete"))
                    return;

                Finish(root["usage"] as JsonObject);
            }

            // 끝까지 받음을 확정한다. 사용량 객체가 있으면 한 번만 기록한다.
            private void Finish(JsonObject? usage)
            {
                _done = true;
                if (usage is null || _recorded)
                    return;

                _recorded = true;
                record(RequestUsage.Read(format, usage));
            }

            private static bool TryParseObject(string data, [NotNullWhen(true)] out JsonObject? root)
            {
                try
                {
                    root = JsonNode.Parse(data) as JsonObject;
                }
                catch (JsonException)
                {
                    root = null;
                }
                return root is not null;
            }

            private static string? TypeOf(JsonObject root) => TypeOrNull(root, "type");

            private static string? TypeOrNull(JsonNode? node, string name)
                => node?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        }
    }
}
