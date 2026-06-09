using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Tests the pipe framing and JSON serialisation in PipeProtocol.
    /// These tests are self-contained — they do not need the service to be running.
    /// </summary>
    [TestClass]
    public class PipeProtocolTests
    {
        // ── Frame round-trip ─────────────────────────────────────────────────────

        [TestMethod]
        public void Frame_RoundTrip_ASCII()
        {
            string original = "{\"type\":\"status\"}";
            byte[] wire     = FrameBytes(original);
            string decoded  = DecodeFrame(wire);
            Assert.AreEqual(original, decoded);
        }

        [TestMethod]
        public void Frame_RoundTrip_Unicode()
        {
            string original = "{\"q\":\"niño файл\"}";
            byte[] wire     = FrameBytes(original);
            string decoded  = DecodeFrame(wire);
            Assert.AreEqual(original, decoded);
        }

        [TestMethod]
        public void Frame_LengthPrefix_IsBodyLength()
        {
            string msg    = "hello";
            byte[] wire   = FrameBytes(msg);
            int    stored = BitConverter.ToInt32(wire, 0);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(msg), stored,
                "First 4 bytes must be the UTF-8 byte count of the payload.");
        }

        // ── PipeProtocol API ─────────────────────────────────────────────────────

        [TestMethod]
        public void MakeStatusResponse_ParseStatusResponse_RoundTrip()
        {
            string json = PipeProtocol.MakeStatusResponse("building", "Crawling C: 42000 entries", 0);
            var result  = PipeProtocol.ParseStatusResponse(json);

            Assert.AreEqual("building", result.state);
            Assert.AreEqual("Crawling C: 42000 entries", result.message);
            Assert.AreEqual(0, result.count);
        }

        [TestMethod]
        public void MakeStatusResponse_Ready_ParsesCount()
        {
            string json    = PipeProtocol.MakeStatusResponse("ready", "Ready", 123456);
            var    result  = PipeProtocol.ParseStatusResponse(json);

            Assert.AreEqual("ready", result.state);
            Assert.AreEqual(123456, result.count);
        }

        [TestMethod]
        public void IsStatusRequest_MatchesCorrectly()
        {
            Assert.IsTrue(PipeProtocol.IsStatusRequest("{\"type\":\"status\"}"),
                "Should recognise status request");
            Assert.IsFalse(PipeProtocol.IsStatusRequest("{\"q\":\"foo\"}"),
                "Should not match a search request");
            Assert.IsFalse(PipeProtocol.IsStatusRequest(null),
                "Should not match null");
        }

        [TestMethod]
        public void MakeSearchRequest_ParseSearchRequest_NoDrive()
        {
            string json   = PipeProtocol.MakeSearchRequest("my query", null);
            var    result = PipeProtocol.ParseSearchRequest(json);

            Assert.AreEqual("my query", result.q);
            Assert.IsNull(result.drive, "No drive should be null");
            Assert.AreEqual(0, result.limit, "No limit should be 0");
        }

        [TestMethod]
        public void MakeSearchRequest_ParseSearchRequest_WithDrive()
        {
            string json   = PipeProtocol.MakeSearchRequest("report", 'c');
            var    result = PipeProtocol.ParseSearchRequest(json);

            Assert.AreEqual("report", result.q);
            Assert.AreEqual('C', result.drive, "Drive should be uppercased");
            Assert.AreEqual(0, result.limit);
        }

        [TestMethod]
        public void MakeSearchRequest_ParseSearchRequest_WithLimit()
        {
            string json   = PipeProtocol.MakeSearchRequest("report", 'c', limit: 50);
            var    result = PipeProtocol.ParseSearchRequest(json);

            Assert.AreEqual("report", result.q);
            Assert.AreEqual('C', result.drive);
            Assert.AreEqual(50, result.limit);
        }

        [TestMethod]
        public void MakeSearchResponse_ParseSearchResponse_Paths()
        {
            var paths = new List<string>
            {
                @"C:\Users\test\report.pdf",
                @"C:\Windows\system32\drivers\etc\hosts"
            };
            string json   = PipeProtocol.MakeSearchResponse(paths);
            var    result = PipeProtocol.ParseSearchResponse(json);

            Assert.AreEqual("ok", result.status);
            Assert.AreEqual(2, result.paths.Count);
            Assert.AreEqual(2, result.total);
            Assert.AreEqual(paths[0], result.paths[0]);
            Assert.AreEqual(paths[1], result.paths[1]);
        }

        [TestMethod]
        public void MakeSearchResponse_TotalDiffersFromCount_WhenLimitApplied()
        {
            var paths = new List<string>();
            for (int i = 0; i < 50; i++) paths.Add(@"C:\file" + i + ".txt");

            string json   = PipeProtocol.MakeSearchResponse(paths, total: 1000);
            var    result = PipeProtocol.ParseSearchResponse(json);

            Assert.AreEqual("ok",  result.status);
            Assert.AreEqual(50,    result.count);
            Assert.AreEqual(1000,  result.total);
            Assert.AreEqual(50,    result.paths.Count);
        }

        [TestMethod]
        public void MakeSearchResponse_EscapesBackslashes()
        {
            // Backslashes in paths must survive JSON serialisation
            var paths = new List<string> { @"C:\folder\sub\file.txt" };
            string json   = PipeProtocol.MakeSearchResponse(paths);
            var    result = PipeProtocol.ParseSearchResponse(json);

            Assert.AreEqual(@"C:\folder\sub\file.txt", result.paths[0]);
        }

        [TestMethod]
        public void MakeSearchResponse_EmptyPaths()
        {
            string json   = PipeProtocol.MakeSearchResponse(new List<string>());
            var    result = PipeProtocol.ParseSearchResponse(json);

            Assert.AreEqual("ok", result.status);
            Assert.AreEqual(0, result.paths.Count);
        }

        // ── Live in-process pipe (server + client in same test) ──────────────────

        [TestMethod]
        [Timeout(5000)]
        public void PipeFraming_LoopbackTest()
        {
            // Spin up a real named-pipe server and client in-process to verify
            // WriteFrame on one end matches ReadFrame on the other.
            const string pipeName = "FSSearch_TestPipe_Loopback";
            string sent     = PipeProtocol.MakeStatusResponse("ready", "Test msg", 99);
            string received = null;
            Exception serverEx = null;

            var serverThread = new Thread(() =>
            {
                try
                {
                    using (var server = new NamedPipeServerStream(
                        pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.None))
                    {
                        server.WaitForConnection();
                        string request = PipeProtocol.ReadFrame(server);
                        PipeProtocol.WriteFrame(server, request + "_ack");
                    }
                }
                catch (Exception ex) { serverEx = ex; }
            }) { IsBackground = true };

            serverThread.Start();
            Thread.Sleep(100);   // give server time to open

            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                client.Connect(2000);
                PipeProtocol.WriteFrame(client, sent);
                received = PipeProtocol.ReadFrame(client);
            }

            serverThread.Join(2000);
            if (serverEx != null) Assert.Fail("Server error: " + serverEx);

            Assert.AreEqual(sent + "_ack", received,
                "Frame sent by client must arrive unmodified at server and back.");
        }

        // ── Helpers ──────────────────────────────────────────────────────────────

        private static byte[] FrameBytes(string text)
        {
            byte[] body  = Encoding.UTF8.GetBytes(text);
            byte[] frame = new byte[4 + body.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, frame, 0, 4);
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            return frame;
        }

        private static string DecodeFrame(byte[] wire)
        {
            using (var ms = new MemoryStream(wire))
                return PipeProtocol.ReadFrame(ms);
        }
    }
}
