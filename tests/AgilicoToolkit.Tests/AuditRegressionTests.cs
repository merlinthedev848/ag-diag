using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgilicoToolkit.Tests;

[TestClass]
public class AuditRegressionTests
{
    [TestMethod]
    public void Logger_Redact_RedactsBearerAuthorizationAndQueryTokens()
    {
        string input = "GET /hub?ClientToken=abc123XYZ&user=1 Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret password=MySecret123!";
        string redacted = Logger.Redact(input);

        Assert.IsFalse(redacted.Contains("abc123XYZ", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("eyJhbGciOiJIUzI1NiJ9.secret", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("MySecret123!", StringComparison.Ordinal));
        Assert.IsTrue(redacted.Contains("ClientToken=[REDACTED]", StringComparison.Ordinal));
        Assert.IsTrue(redacted.Contains("Authorization: Bearer [REDACTED]", StringComparison.Ordinal));
        Assert.IsTrue(redacted.Contains("password=[REDACTED]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void VoipTools_ParseSrvResponse_IgnoresTruncatedSrvRdata()
    {
        // Minimal DNS response header: 0 questions, 1 answer
        var packet = new List<byte>
        {
            0x12, 0x34, // TxID
            0x81, 0x80, // Flags (Response)
            0x00, 0x00, // QDCOUNT = 0
            0x00, 0x01, // ANCOUNT = 1
            0x00, 0x00, // NSCOUNT = 0
            0x00, 0x00, // ARCOUNT = 0
            // Answer RR: root name (0x00), Type SRV (0x0021), Class IN (0x0001), TTL (0), RDLENGTH = 3 (< 6 invalid)
            0x00,
            0x00, 0x21,
            0x00, 0x01,
            0x00, 0x00, 0x00, 0x3C,
            0x00, 0x03,
            0x01, 0x02, 0x03
        };

        var records = agilicomsptoolkit.VoipTools.ParseSrvResponse(packet.ToArray());
        Assert.AreEqual(0, records.Count);
    }

    [TestMethod]
    public void PcapCapturer_IpFilter_EnforcesFilterOnIpv6Packets()
    {
        using var capturer = new agilicomsptoolkit.PcapCapturer();
        capturer.Start(ipFilter: "2001:db8::1");

        // Build a minimal 40-byte IPv6 packet with src=2001:db8::2, dst=2001:db8::3 (non-matching)
        byte[] nonMatching = new byte[40];
        nonMatching[0] = 0x60; // Version 6
        System.Net.IPAddress.Parse("2001:db8::2").TryWriteBytes(nonMatching.AsSpan(8, 16), out _);
        System.Net.IPAddress.Parse("2001:db8::3").TryWriteBytes(nonMatching.AsSpan(24, 16), out _);
        capturer.RecordRawIpPacket(nonMatching);
        Assert.AreEqual(0, capturer.PacketCount);

        // Build a matching 40-byte IPv6 packet with src=2001:db8::1
        byte[] matching = new byte[40];
        matching[0] = 0x60;
        System.Net.IPAddress.Parse("2001:db8::1").TryWriteBytes(matching.AsSpan(8, 16), out _);
        System.Net.IPAddress.Parse("2001:db8::3").TryWriteBytes(matching.AsSpan(24, 16), out _);
        capturer.RecordRawIpPacket(matching);
        Assert.AreEqual(1, capturer.PacketCount);
    }

    [TestMethod]
    public void AudioConverter_CalculateProgressPercent_UsesMicroseconds()
    {
        // FFmpeg emits out_time_ms in microseconds: 5,000,000 us = 5.0 seconds out of 10.0 seconds = 50%
        double pct = agilicomsptoolkit.AudioConverter.CalculateProgressPercent(5_000_000, 10.0);
        Assert.AreEqual(50.0, pct, 0.01);

        // Clamps to 100% if out_time slightly exceeds duration
        double clamped = agilicomsptoolkit.AudioConverter.CalculateProgressPercent(12_000_000, 10.0);
        Assert.AreEqual(100.0, clamped, 0.01);
    }

    [TestMethod]
    public void PingTracker_CsvEscape_NeutralizesFormulaInjection()
    {
        Assert.AreEqual("'=CMD|' /C calc'!A0", agilicomsptoolkit.PingTracker.CsvEscape("=CMD|' /C calc'!A0"));
        Assert.AreEqual("\"'=1+1,2\"", agilicomsptoolkit.PingTracker.CsvEscape("=1+1,2"));
        Assert.AreEqual("8.8.8.8", agilicomsptoolkit.PingTracker.CsvEscape("8.8.8.8"));
    }

    [TestMethod]
    public void FirewallStatusDialog_MapFirewallAction_MapsCimEnumsCorrectly()
    {
        using var doc = JsonDocument.Parse("{\"notCfg\":0,\"allow\":2,\"block\":4,\"strAllow\":\"Allow\"}");
        var root = doc.RootElement;

        Assert.AreEqual("NotConfigured (Block)", agilicomsptoolkit.FirewallStatusDialog.MapFirewallAction(root.GetProperty("notCfg"), isOutbound: false));
        Assert.AreEqual("NotConfigured (Allow)", agilicomsptoolkit.FirewallStatusDialog.MapFirewallAction(root.GetProperty("notCfg"), isOutbound: true));
        Assert.AreEqual("Allow", agilicomsptoolkit.FirewallStatusDialog.MapFirewallAction(root.GetProperty("allow"), isOutbound: false));
        Assert.AreEqual("Block", agilicomsptoolkit.FirewallStatusDialog.MapFirewallAction(root.GetProperty("block"), isOutbound: true));
        Assert.AreEqual("Allow", agilicomsptoolkit.FirewallStatusDialog.MapFirewallAction(root.GetProperty("strAllow"), isOutbound: false));
    }

    [TestMethod]
    public void M365ManagerDialog_EscapePowerShellString_StripsNewlinesAndEscapesSpecialChars()
    {
        string malicious = "user@contoso.com\"\r\nStart-Process calc.exe\n$env:SECRET`test\u2028\u201Dinjected";
        string escaped = agilicomsptoolkit.M365ManagerDialog.EscapePowerShellString(malicious);

        Assert.IsFalse(escaped.Contains('\r'));
        Assert.IsFalse(escaped.Contains('\n'));
        Assert.IsFalse(escaped.Contains('\u2028'));
        Assert.IsTrue(escaped.Contains("`\""));
        Assert.IsTrue(escaped.Contains("`\u201D"));
        Assert.IsTrue(escaped.Contains("`$env:SECRET"));
        Assert.IsTrue(escaped.Contains("``test"));
    }

    [TestMethod]
    public void VoipTools_ParseSrvResponse_HandlesTruncatedQuestionsBlockGracefully()
    {
        // Malformed DNS response claiming QDCOUNT = 100 but containing no question bytes
        byte[] malformed = new byte[]
        {
            0x12, 0x34,
            0x81, 0x80,
            0x00, 0x64, // QDCOUNT = 100
            0x00, 0x01, // ANCOUNT = 1
            0x00, 0x00,
            0x00, 0x00
        };

        var records = agilicomsptoolkit.VoipTools.ParseSrvResponse(malformed);
        Assert.AreEqual(0, records.Count);
    }

    [TestMethod]
    public void NetworkEngine_ParseStunResponse_PrioritizesXorMappedAddressOverMappedAddress()
    {
        var engine = new agilicomsptoolkit.NetworkEngine();

        // Build STUN Binding Success Response with XOR-MAPPED-ADDRESS (203.0.113.5:54321)
        // followed by a NAT-ALG-mangled MAPPED-ADDRESS (192.168.1.10:5060)
        int xorPort = 54321 ^ 0x2112;
        var packet = new List<byte>
        {
            0x01, 0x01, // Binding Success Response
            0x00, 0x18, // Message Length = 24 bytes (two 12-byte attributes)
            0x21, 0x12, 0xA4, 0x42, // Magic Cookie
            1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, // Transaction ID
            // Attribute 1: XOR-MAPPED-ADDRESS (0x0020), len 8, family IPv4 (0x01)
            0x00, 0x20, 0x00, 0x08,
            0x00, 0x01,
            (byte)(xorPort >> 8), (byte)(xorPort & 0xFF),
            (byte)(203 ^ 0x21), (byte)(0 ^ 0x12), (byte)(113 ^ 0xA4), (byte)(5 ^ 0x42),
            // Attribute 2: MAPPED-ADDRESS (0x0001), len 8, family IPv4 (0x01) -> 192.168.1.10:5060
            0x00, 0x01, 0x00, 0x08,
            0x00, 0x01,
            0x13, 0xC4,
            192, 168, 1, 10
        };

        var (ip, port) = engine.ParseStunResponse(packet.ToArray());
        Assert.IsNotNull(ip);
        Assert.AreEqual("203.0.113.5", ip.ToString());
        Assert.AreEqual(54321, port);
    }
}
