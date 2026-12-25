using Shark.Client.Proxy.Http.Constants;

namespace Shark.Client.Proxy.Http
{
    public class HttpProxyResponse
    {
        public string Version { set; get; } = HttpProxy.VERSION;
        public HttpProxyStatus Status { set; get; }

        public HttpProxyResponse()
        {
        }

        public HttpProxyResponse(HttpProxyStatus status)
        {
            Status = status;
        }

        public override string ToString()
        {
            // RFC 9110 §9.3.6: 200 Connection Established MUST NOT include Content-Length or Connection: close.
            if (Status.Code == HttpProxyStatus.CONNECTION_ESTABLISHED.Code)
            {
                return $"{Version} {Status}\r\n\r\n";
            }

            return $"{Version} {Status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        }
    }

    public struct HttpProxyStatus(int code, string message)
    {
        public static readonly HttpProxyStatus CONNECTION_ESTABLISHED = new(200, "Connection Established");
        public static readonly HttpProxyStatus BAD_REQUEST = new(400, "Bad Request");
        public static readonly HttpProxyStatus UNAUTHORIZED = new(407, "Unauthorized");
        public static readonly HttpProxyStatus REQUEST_HEADER_FIELDS_TOO_LARGE = new(431, "Request Header Fields Too Large");
        public static readonly HttpProxyStatus NOT_IMPLEMENTED = new(501, "Not Implemented");
        public static readonly HttpProxyStatus BAD_GATEWAY = new(502, "Bad Gateway");
        public static readonly HttpProxyStatus GATEWAY_TIMEOUT = new(504, "Gateway Timeout");

        public int Code { set; get; } = code;
        public string Message { get; set; } = message;

        public override readonly string ToString() => $"{Code} {Message}";
    }
}
