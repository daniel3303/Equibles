using Equibles.Core.Extensions;
using FluentAssertions;

namespace Equibles.UnitTests.Core;

public class RegistrableDomainTests
{
    [Theory]
    [InlineData("ir.acme.com", "www.acme.com")]
    [InlineData("IR.Acme.com.", "acme.com")]
    [InlineData("home.kepco.co.kr", "kepco.co.kr")]
    [InlineData("webcasting.buchanan.uk.com", "vm.buchanan.uk.com")]
    // The listed name itself is its operator's own site.
    [InlineData("cloudflare.net", "cloudflare.net")]
    [InlineData(
        "ec2-100-31-175-58.compute-1.amazonaws.com",
        "ec2-100-31-175-58.compute-1.amazonaws.com"
    )]
    // One name in both of its spellings.
    [InlineData("ir.bücher.example", "xn--bcher-kva.example")]
    [InlineData("a.city.kawasaki.jp", "b.city.kawasaki.jp")]
    [InlineData("ir.www.uk.com", "www.uk.com")]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("[2001:db8::1]", "[2001:db8::1]")]
    [InlineData("[2001:db8::1]", "2001:0DB8:0:0::1")]
    public void Share_HostsOfOneOwner_IsTrue(string a, string b)
    {
        RegistrableDomain.Share(a, b).Should().BeTrue();
    }

    [Theory]
    [InlineData("hdfc.bank.in", "www.icici.bank.in")]
    [InlineData("cranswick.plc.uk", "www.castings.plc.uk")]
    [InlineData("www.mtg.gr.jp", "www.shimamura.gr.jp")]
    [InlineData("www.asj.ad.jp", "www.iij.ad.jp")]
    [InlineData("www.kogas.or.kr", "www.talos.or.kr")]
    [InlineData("www.bailian.sh.cn", "www.skmic.sh.cn")]
    [InlineData("www.judges.uk.com", "www.distil.uk.com")]
    [InlineData("kincoracopper.webflow.io", "bioxytraninc.webflow.io")]
    [InlineData("aptusindia.s3.us-east-1.amazonaws.com", "aartidrugs.s3.amazonaws.com")]
    // Whoever holds a name under a listed one is not its operator, "www" included.
    [InlineData("customer.cloudflare.net", "cloudflare.net")]
    [InlineData("www.cloudflare.net", "cloudflare.net")]
    [InlineData("www.co.de", "co.de")]
    [InlineData("www.uk.com", "uk.com")]
    [InlineData("ir.www.uk.com", "uk.com")]
    // Addresses share no owner because they end in the same numbers.
    [InlineData("203.0.113.7", "198.51.113.7")]
    [InlineData("[2001:db8::1]", "[2001:db8::2]")]
    [InlineData("acme.com", "acme.co")]
    [InlineData("localhost", "localhost")]
    [InlineData(null, null)]
    [InlineData("", "acme.com")]
    public void Share_HostsOfStrangers_IsFalse(string a, string b)
    {
        RegistrableDomain.Share(a, b).Should().BeFalse();
    }

    [Theory]
    [InlineData("d2ghdaxqb194v2.cloudfront.net", "dd7pmep5szm19.cloudfront.net", true)]
    [InlineData("siyaram-images.s3.ap-south-1.amazonaws.com", "s3.amazonaws.com", true)]
    [InlineData("ir.acme.com", "www.acme.com", true)]
    [InlineData("hdfc.bank.in", "www.icici.bank.in", false)]
    [InlineData("www.amada.co.jp", "www.toei-anim.co.jp", false)]
    [InlineData("www.cloudfront.net", "cloudfront.net", true)]
    [InlineData("[2001:db8::1]", "2001:0db8::1", true)]
    [InlineData("[2001:db8::1]", "[2001:db8::2]", false)]
    public void ShareOperator_JoinsThePlatformsCustomers_NotTheRegistrys(
        string a,
        string b,
        bool expected
    )
    {
        RegistrableDomain.ShareOperator(a, b).Should().Be(expected);
    }

    [Theory]
    [InlineData("https", "https")]
    [InlineData(".com", "com")]
    [InlineData("co.jp", "co.jp")]
    [InlineData("www.hdfc.bank.in", "hdfc.bank.in")]
    [InlineData("a.b.unlisted-ending", "b.unlisted-ending")]
    [InlineData("ir.www.ck", "www.ck")]
    [InlineData("shop.acme.other.ck", "acme.other.ck")]
    [InlineData("[2001:0DB8::0001]", "2001:db8::1")]
    public void Of_NamesTheRegisteredPart(string host, string expected)
    {
        RegistrableDomain.Of(host).Should().Be(expected);
    }
}
