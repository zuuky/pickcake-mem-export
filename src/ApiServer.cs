using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PixCakeMemExport
{
    public sealed class ApiServer
    {
        private sealed class Reply
        {
            public int Status;
            public string ContentType;
            public byte[] Body;
            public Dictionary<string, string> Headers = new Dictionary<string, string>();

            public static Reply Json(int status, object value)
            {
                Reply reply = new Reply();
                reply.Status = status;
                reply.ContentType = "application/json; charset=utf-8";
                reply.Body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(value));
                reply.Headers["Cache-Control"] = "no-store";
                return reply;
            }

            public static Reply Empty(int status)
            {
                Reply reply = new Reply();
                reply.Status = status;
                reply.Body = new byte[0];
                reply.Headers["Cache-Control"] = "no-store";
                return reply;
            }
        }

        private sealed class ApiError : Exception
        {
            public readonly int Status;
            public readonly string Code;
            public ApiError(int status, string code, string message) : base(message)
            {
                Status = status; Code = code;
            }
        }

        private const int MaxBodyBytes = 1024 * 1024;
        private readonly string prefix;
        private readonly ExtractionManager manager;
        private readonly int ownPid;
        private readonly DateTime startedUtc = DateTime.UtcNow;
        private HttpListener listener;
        private Thread acceptThread;
        private volatile bool running;

        public ApiServer(string prefix, ExtractionManager manager)
        {
            this.prefix = prefix;
            this.manager = manager;
            using (System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess()) ownPid = process.Id;
        }

        public void Start()
        {
            listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Name = "PixCakeApiAccept";
            acceptThread.Start();
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
            manager.StopAll();
            try { if (acceptThread != null) acceptThread.Join(1500); } catch { }
        }

        private void AcceptLoop()
        {
            while (running)
            {
                HttpListenerContext context;
                try { context = listener.GetContext(); }
                catch (HttpListenerException) { if (running) { Thread.Sleep(50); continue; } break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                if (!running) { try { context.Response.Abort(); } catch { } break; }
                ThreadPool.QueueUserWorkItem(delegate(object state) { Handle((HttpListenerContext)state); }, context);
            }
        }

        private void Handle(HttpListenerContext context)
        {
            Reply reply;
            try { reply = Route(context); }
            catch (ApiError error)
            {
                reply = ErrorReply(error.Status, error.Code, error.Message);
            }
            catch (Exception error)
            {
                reply = ErrorReply(500, "internal_error", error.Message);
            }
            try
            {
                Send(context, reply);
            }
            catch { }
            finally
            {
                try { context.Response.Close(); } catch { }
            }
        }

        private Reply Route(HttpListenerContext context)
        {
            string method = context.Request.HttpMethod;
            string path = context.Request.Url.AbsolutePath;
            string[] parts = path.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (method == "OPTIONS") return Reply.Empty(204);

            if (method == "GET" && parts.Length == 0) return Root();
            if (method == "GET" && parts.Length == 1 && parts[0] == "health") return Health();
            if (parts.Length >= 2 && parts[0] == "v1" && parts[1] == "sessions")
            {
                if (parts.Length == 2 && method == "GET") return ListSessions();
                if (parts.Length == 2 && method == "POST") return CreateSession(context);
                if (parts.Length >= 3)
                {
                    string id = parts[2];
                    ExtractionSession session = manager.Get(id);
                    if (session == null) throw new ApiError(404, "session_not_found", "未找到该提取会话。");
                    if (parts.Length == 3 && method == "GET") return Reply.Json(200, session.Snapshot());
                    if (parts.Length == 3 && method == "DELETE")
                    {
                        manager.Delete(id);
                        return Reply.Empty(204);
                    }
                    if (parts.Length == 4 && parts[3] == "image" && method == "GET") return Image(context, session);
                }
            }
            throw new ApiError(404, "not_found", "接口不存在：" + method + " " + path);
        }

        private Reply Root()
        {
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["name"] = "PixCakeMemExport API";
            data["version"] = "3.2.7";
            data["endpoints"] = new string[] { "GET /health", "GET /v1/sessions", "POST /v1/sessions", "GET /v1/sessions/{id}", "GET /v1/sessions/{id}/image", "DELETE /v1/sessions/{id}" };
            return Reply.Json(200, data);
        }

        private Reply Health()
        {
            int[] pids;
            try { pids = MemorySession.GetPixcakePids(); } catch { pids = new int[0]; }
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["ok"] = true;
            data["name"] = "PixCakeMemExport API";
            data["version"] = "3.2.7";
            data["pid"] = ownPid;
            data["uptimeSeconds"] = Math.Round((DateTime.UtcNow - startedUtc).TotalSeconds, 1);
            data["pixcakePids"] = pids;
            data["sessionCount"] = manager.Count;
            data["templatesDirectory"] = WatermarkStore.TemplatesDirectory;
            return Reply.Json(200, data);
        }

        private Reply ListSessions()
        {
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["sessions"] = manager.ListSnapshots();
            return Reply.Json(200, data);
        }

        private Reply CreateSession(HttpListenerContext context)
        {
            Dictionary<string, object> body = ReadJsonObject(context);
            string originalPath = GetString(body, "originalPath", true);
            double threshold = GetDouble(body, "thresholdPercent", 15.0, 0.1, 100.0);
            int interval = GetInt(body, "intervalMs", 2000, 200, 60000);
            int pid = GetInt(body, "pid", 0, 0, int.MaxValue);
            int waitMs = GetInt(body, "waitMs", 0, 0, 60000);
            ExtractionSession session;
            try { session = manager.Create(originalPath, threshold, interval, pid); }
            catch (FileNotFoundException error) { throw new ApiError(400, "original_not_found", error.Message); }
            catch (Exception error) { throw new ApiError(400, "invalid_original", error.Message); }
            if (waitMs > 0) session.WaitForImage(waitMs);
            Reply reply = Reply.Json(201, session.Snapshot());
            reply.Headers["Location"] = "/v1/sessions/" + session.Id;
            return reply;
        }

        private Reply Image(HttpListenerContext context, ExtractionSession session)
        {
            int waitMs = 0;
            string waitText = QueryValue(context.Request.Url.Query, "waitMs");
            if (!string.IsNullOrEmpty(waitText) && (!int.TryParse(waitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out waitMs) || waitMs < 0 || waitMs > 60000))
                throw new ApiError(400, "invalid_wait", "waitMs 必须在 0 到 60000 之间。");
            ImageArtifact image = session.WaitForImage(waitMs);
            if (image == null)
            {
                Dictionary<string, object> error = new Dictionary<string, object>();
                error["error"] = "image_not_ready";
                error["message"] = "尚未提取到编辑后的图片，请稍后重试或使用 waitMs 长轮询。";
                error["session"] = session.Snapshot();
                return Reply.Json(409, error);
            }
            string ifNoneMatch = context.Request.Headers["If-None-Match"];
            if (ETagMatches(ifNoneMatch, image.ETag))
            {
                Reply notModified = Reply.Empty(304);
                notModified.Headers["ETag"] = image.ETag;
                return notModified;
            }
            Reply reply = new Reply();
            reply.Status = 200;
            reply.ContentType = "image/png";
            reply.Body = image.Png;
            reply.Headers["ETag"] = image.ETag;
            reply.Headers["X-Image-Sha256"] = image.Sha256;
            reply.Headers["Cache-Control"] = "no-cache";
            return reply;
        }

        private static bool ETagMatches(string header, string etag)
        {
            if (string.IsNullOrEmpty(header)) return false;
            string[] parts = header.Split(',');
            foreach (string raw in parts)
            {
                string value = raw.Trim();
                if (value.StartsWith("W/", StringComparison.Ordinal)) value = value.Substring(2).Trim();
                if (value == etag || value == "*") return true;
            }
            return false;
        }

        private static Dictionary<string, object> ReadJsonObject(HttpListenerContext context)
        {
            byte[] bytes;
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int read;
                while ((read = context.Request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (ms.Length + read > MaxBodyBytes) throw new ApiError(413, "body_too_large", "JSON 请求体超过 1 MB。");
                    ms.Write(buffer, 0, read);
                }
                bytes = ms.ToArray();
            }
            if (bytes.Length == 0) throw new ApiError(400, "invalid_json", "缺少 JSON 请求体。");
            string text = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF');
            try
            {
                Dictionary<string, object> value = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
                if (value == null) throw new ApiError(400, "invalid_json", "请求体必须是 JSON 对象。");
                return value;
            }
            catch (ApiError) { throw; }
            catch (Exception error) { throw new ApiError(400, "invalid_json", "JSON 解析失败：" + error.Message); }
        }

        private static string GetString(Dictionary<string, object> body, string name, bool required)
        {
            object value;
            if (!body.TryGetValue(name, out value) || value == null)
            {
                if (required) throw new ApiError(400, "invalid_argument", "缺少字段 " + name + "。");
                return null;
            }
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (required && string.IsNullOrWhiteSpace(text)) throw new ApiError(400, "invalid_argument", "字段 " + name + " 不能为空。");
            return text;
        }

        private static double GetDouble(Dictionary<string, object> body, string name, double fallback, double min, double max)
        {
            object value;
            if (!body.TryGetValue(name, out value) || value == null) return fallback;
            double number;
            try { number = Convert.ToDouble(value, CultureInfo.InvariantCulture); }
            catch { throw new ApiError(400, "invalid_argument", "字段 " + name + " 必须是数字。"); }
            if (double.IsNaN(number) || double.IsInfinity(number) || number < min || number > max)
                throw new ApiError(400, "invalid_argument", "字段 " + name + " 必须在 " + min.ToString(CultureInfo.InvariantCulture) + " 到 " + max.ToString(CultureInfo.InvariantCulture) + " 之间。");
            return number;
        }

        private static int GetInt(Dictionary<string, object> body, string name, int fallback, int min, int max)
        {
            object value;
            if (!body.TryGetValue(name, out value) || value == null) return fallback;
            int number;
            try { number = Convert.ToInt32(value, CultureInfo.InvariantCulture); }
            catch { throw new ApiError(400, "invalid_argument", "字段 " + name + " 必须是整数。"); }
            if (number < min || number > max) throw new ApiError(400, "invalid_argument", "字段 " + name + " 超出允许范围。");
            return number;
        }

        private static string QueryValue(string query, string name)
        {
            if (string.IsNullOrEmpty(query)) return null;
            string trimmed = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
            string[] pairs = trimmed.Split('&');
            foreach (string pair in pairs)
            {
                if (pair.Length == 0) continue;
                int equals = pair.IndexOf('=');
                string key = equals >= 0 ? pair.Substring(0, equals) : pair;
                if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal)) continue;
                return equals >= 0 ? Uri.UnescapeDataString(pair.Substring(equals + 1).Replace("+", " ")) : "";
            }
            return null;
        }

        private static Reply ErrorReply(int status, string code, string message)
        {
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["error"] = code;
            data["message"] = message;
            return Reply.Json(status, data);
        }

        private static void Send(HttpListenerContext context, Reply reply)
        {
            HttpListenerResponse response = context.Response;
            response.StatusCode = reply.Status;
            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type, If-None-Match";
            response.Headers["Access-Control-Expose-Headers"] = "ETag, X-Image-Sha256, Location";
            if (reply.ContentType != null) response.ContentType = reply.ContentType;
            foreach (KeyValuePair<string, string> header in reply.Headers) response.Headers[header.Key] = header.Value;
            long length = reply.Body != null ? reply.Body.Length : 0;
            response.ContentLength64 = length;
            if (length > 0 && context.Request.HttpMethod != "HEAD") response.OutputStream.Write(reply.Body, 0, reply.Body.Length);
        }
    }
}
