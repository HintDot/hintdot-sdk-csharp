using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class HttpClientTransportTests
    {
        /* A one-request HTTP server on a free local port: answers with the given text, or never when it is null. */
        private sealed class OneShotServer : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly ManualResetEventSlim stop = new ManualResetEventSlim(false);
            public string Received;

            public OneShotServer(string answer)
            {
                listener.Start();
                Task.Run(() => Serve(answer));
            }

            public string Url => "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1/events";

            private void Serve(string answer)
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        Received = ReadRequest(stream);
                        if (answer == null)
                        {
                            stop.Wait();
                            return;
                        }

                        byte[] bytes = Encoding.ASCII.GetBytes(answer);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
                catch (Exception)
                {
                    /* The listener was stopped. */
                }
            }

            private static string ReadRequest(Stream stream)
            {
                var text = new StringBuilder();
                var buffer = new byte[4096];
                int headerEnd = -1;
                int length = 0;
                while (true)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        return text.ToString();
                    }

                    text.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    string all = text.ToString();
                    if (headerEnd < 0 && (headerEnd = all.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                    {
                        foreach (string line in all.Substring(0, headerEnd).Split('\n'))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            {
                                length = int.Parse(line.Substring(15).Trim());
                            }
                        }
                    }

                    if (headerEnd >= 0 && Encoding.UTF8.GetByteCount(all) >= headerEnd + 4 + length)
                    {
                        return all;
                    }
                }
            }

            public void Dispose()
            {
                stop.Set();
                listener.Stop();
            }
        }

        private static HttpResult PostAndWait(HttpClientTransport transport, string url, out bool answered)
        {
            HttpResult result = default(HttpResult);
            var done = new ManualResetEventSlim(false);
            transport.Post(url, "{\"api_key\":\"key\"}", r =>
            {
                result = r;
                done.Set();
            });
            answered = done.Wait(TimeSpan.FromSeconds(10));
            return result;
        }

        /* Scenario N9. */
        [Test]
        public void TheStatusTheRetryAfterAndTheBodyComeBack()
        {
            using (var server = new OneShotServer("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 7\r\n"
                                                  + "Content-Length: 2\r\nConnection: close\r\n\r\nok"))
            {
                HttpResult result = PostAndWait(new HttpClientTransport(TimeSpan.FromSeconds(5)), server.Url, out bool answered);

                Assert.That(answered, Is.True);
                Assert.That(result.Status, Is.EqualTo(429));
                Assert.That(result.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(7)));
                Assert.That(result.Body, Is.EqualTo("ok"));
                Assert.That(server.Received, Does.StartWith("POST /v1/events"));
                Assert.That(server.Received, Does.Contain("application/json"));
                Assert.That(server.Received, Does.EndWith("{\"api_key\":\"key\"}"));
            }
        }

        /* Scenario P13: a screenshot goes as image/jpeg with the key in its header. */
        [Test]
        public void AJpegGoesWithItsTypeAndTheKeyInAHeader()
        {
            using (var server = new OneShotServer("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"))
            {
                HttpResult result = default(HttpResult);
                var done = new ManualResetEventSlim(false);
                new HttpClientTransport(TimeSpan.FromSeconds(5)).PostFile(server.Url, "key", "image/jpeg", null,
                    Encoding.ASCII.GetBytes("picture"), null, r =>
                    {
                        result = r;
                        done.Set();
                    });

                Assert.That(done.Wait(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(result.Status, Is.EqualTo(201));
                Assert.That(server.Received, Does.Contain("image/jpeg"));
                Assert.That(server.Received, Does.Contain("X-Api-Key: key"));
                Assert.That(server.Received, Does.EndWith("picture"));
            }
        }

        /* Scenario P27: a save goes from disk with its length, its type and its headers. */
        [Test]
        public void AFileGoesFromDiskWithItsLengthAndHeaders()
        {
            string file = System.IO.Path.GetTempFileName();
            try
            {
                System.IO.File.WriteAllBytes(file, Encoding.ASCII.GetBytes("gzipped-save"));
                using (var server = new OneShotServer("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"))
                {
                    HttpResult result = default(HttpResult);
                    var done = new ManualResetEventSlim(false);
                    new HttpClientTransport(TimeSpan.FromSeconds(5)).PostFile(server.Url, "key", "application/gzip",
                        new System.Collections.Generic.Dictionary<string, string> { ["X-File-Name"] = "slot%201.sav" },
                        null, file, r =>
                        {
                            result = r;
                            done.Set();
                        });

                    Assert.That(done.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    Assert.That(result.Status, Is.EqualTo(201));
                    Assert.That(server.Received, Does.Contain("application/gzip"));
                    Assert.That(server.Received, Does.Contain("Content-Length: 12"));
                    Assert.That(server.Received, Does.Contain("X-File-Name: slot%201.sav"));
                    Assert.That(server.Received, Does.EndWith("gzipped-save"));
                }
            }
            finally
            {
                System.IO.File.Delete(file);
            }
        }

        /* Scenario P24: a file that is gone ends with no answer, never an exception. */
        [Test]
        public void AFileThatCannotBeReadIsStatusZero()
        {
            HttpResult result = new HttpResult(-1);
            new HttpClientTransport(TimeSpan.FromSeconds(5)).PostFile("http://127.0.0.1:1/", "key", "application/gzip",
                null, null, System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".gz"), r => result = r);

            Assert.That(result.Status, Is.Zero);
        }

        /* Scenario N9. */
        [Test]
        public void NoServerIsStatusZero()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            HttpResult result = PostAndWait(new HttpClientTransport(TimeSpan.FromSeconds(5)),
                "http://127.0.0.1:" + port + "/v1/events", out bool answered);

            Assert.That(answered, Is.True);
            Assert.That(result.Status, Is.Zero);
        }

        /* Scenario N9. */
        [Test]
        public void NoAnswerInTimeIsStatusZero()
        {
            using (var server = new OneShotServer(null))
            {
                HttpResult result = PostAndWait(new HttpClientTransport(TimeSpan.FromMilliseconds(300)), server.Url,
                    out bool answered);

                Assert.That(answered, Is.True);
                Assert.That(result.Status, Is.Zero);
            }
        }
    }
}
