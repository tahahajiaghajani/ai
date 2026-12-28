using System.Net;
using System.Net.Sockets;
using Raval.App.Install;

namespace Raval.Tests.Packaging;

public class PortPickerTests
{
    private static Func<int, bool> FreeExcept(params int[] busy) => p => !busy.Contains(p);

    [Fact]
    public void First_install_takes_the_standard_ports()
    {
        var taken = new HashSet<int>();
        Assert.Equal(5432, PortPicker.Pick("PostgreSQL", PortRequest.Auto, null, PortPicker.Pg, FreeExcept(), taken).Port);
        Assert.Equal(443, PortPicker.Pick("HTTPS", PortRequest.Auto, null, PortPicker.Https, FreeExcept(), taken).Port);
        Assert.Equal(80, PortPicker.Pick("HTTP", PortRequest.Auto, null, PortPicker.Http, FreeExcept(), taken).Port);
        Assert.Equal(new HashSet<int> { 5432, 443, 80 }, taken);
    }

    [Fact]
    public void Busy_ports_fall_back_in_order()
    {
        var taken = new HashSet<int>();
        var https = PortPicker.Pick("HTTPS", PortRequest.Auto, null, PortPicker.Https, FreeExcept(443, 8443), taken);
        Assert.Equal(9443, https.Port);
        Assert.Contains("443 is in use", https.Note);
        Assert.Equal(8080, PortPicker.Pick("HTTP", PortRequest.Auto, null, PortPicker.Http, FreeExcept(80), taken).Port);
        Assert.Equal(5433, PortPicker.Pick("PostgreSQL", PortRequest.Auto, null, PortPicker.Pg, FreeExcept(5432), taken).Port);
    }

    [Fact]
    public void A_given_port_is_used_as_given_or_refused()
    {
        Assert.Equal(4443, PortPicker.Pick("HTTPS", PortRequest.Of(4443), 443, PortPicker.Https, FreeExcept(), new HashSet<int>()).Port);
        var e = Assert.Throws<SetupException>(() => PortPicker.Pick("HTTPS", PortRequest.Of(443), null, PortPicker.Https, FreeExcept(443), new HashSet<int>()));
        Assert.Contains("443", e.Message);
        Assert.Contains("in use", e.Message);
        Assert.Throws<SetupException>(() => PortPicker.Pick("HTTP", PortRequest.Of(8443), null, PortPicker.Http, FreeExcept(), new HashSet<int> { 8443 }));
    }

    [Fact]
    public void Upgrade_keeps_the_configured_port()
    {
        var kept = PortPicker.Pick("HTTPS", PortRequest.Auto, 9443, PortPicker.Https, FreeExcept(443), new HashSet<int>());
        Assert.Equal(9443, kept.Port);
        Assert.Contains("keeps", kept.Note);
        var moved = PortPicker.Pick("HTTPS", PortRequest.Auto, 9443, PortPicker.Https, FreeExcept(9443), new HashSet<int>());
        Assert.Equal(443, moved.Port);
        Assert.Contains("now in use", moved.Note);
    }

    [Fact]
    public void Turned_off_ports_stay_off()
    {
        Assert.Equal(0, PortPicker.Pick("HTTP", PortRequest.Off, 80, PortPicker.Http, FreeExcept(), new HashSet<int>()).Port);
        Assert.Equal(0, PortPicker.Pick("HTTP", PortRequest.Auto, 0, PortPicker.Http, FreeExcept(), new HashSet<int>()).Port);
    }

    [Fact]
    public void Ports_of_this_installation_are_never_shared()
    {
        var taken = new HashSet<int> { 443 };
        Assert.Equal(8443, PortPicker.Pick("HTTPS", PortRequest.Auto, null, PortPicker.Https, FreeExcept(), taken).Port);
        Assert.Contains(8443, taken);
    }

    [Fact]
    public void No_free_candidate_is_an_error()
    {
        var e = Assert.Throws<SetupException>(() => PortPicker.Pick("PostgreSQL", PortRequest.Auto, null, PortPicker.Pg, _ => false, new HashSet<int>()));
        Assert.Contains("no free port", e.Message);
    }

    [Fact]
    public void The_ai_runtime_ports_are_not_candidates() =>
        Assert.DoesNotContain(PortPicker.Http.Concat(PortPicker.Https).Concat(PortPicker.Pg), p => p is >= 18080 and < 18200);

    [Theory]
    [InlineData(null, "Auto", 0)]
    [InlineData("", "Auto", 0)]
    [InlineData("AUTO", "Auto", 0)]
    [InlineData("0", "Disabled", 0)]
    [InlineData("off", "Disabled", 0)]
    [InlineData("8443", "Explicit", 8443)]
    public void Parse_port_options(string? text, string mode, int port)
    {
        var r = PortRequest.Parse(text, "--https-port", allowOff: true);
        Assert.Equal(Enum.Parse<PortMode>(mode), r.Mode);
        Assert.Equal(port, r.Port);
    }

    [Theory]
    [InlineData("70000")]
    [InlineData("-1")]
    [InlineData("abc")]
    public void Invalid_ports_are_refused(string text) => Assert.Throws<UsageException>(() => PortRequest.Parse(text, "--http-port", allowOff: true));

    [Fact]
    public void PostgreSQL_cannot_be_turned_off() => Assert.Throws<UsageException>(() => PortRequest.Parse("0", "--pg-port", allowOff: false));

    [Fact]
    public void A_listening_port_is_not_free()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.False(PortPicker.IsFree(port, loopbackOnly: true));
            Assert.True(PortPicker.Listening(port));
        }
        finally { listener.Stop(); }
    }
}
