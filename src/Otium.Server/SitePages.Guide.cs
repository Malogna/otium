using System.Globalization;
using Otium.Core.Fees;

namespace Otium.Server;

/// <summary>
/// "How to earn money with your idle computer" (/earn-money-with-idle-computer): for people who search for the outcome
/// and don't know yet that mining, GPU rental or bandwidth sharing is how. The guides that rank for it list apps without
/// saying what's left after electricity, so this one leads with that, from today's prices, and sends people to other apps
/// where those fit better.
/// </summary>
internal static partial class SitePages
{
    private const string GuidePath = "/earn-money-with-idle-computer";

    /// <summary>When the other apps' own pages, named under the guide's table, were last read.</summary>
    private const string GuideChecked = "19 December 2026";

    /// <summary>The electricity prices in the guide's table, in $/kWh: free (rent included), cheap, and expensive.</summary>
    private static readonly double[] GuidePrices = [0, 0.15, 0.30];

    private static readonly (string Text, string Url)[] GuideSources =
    [
        ("IdleShare", "https://idleshare.ai/gpu-pilot"),
        ("Salad", "https://salad.com/download/"),
        ("GamerHash", "https://gamerhash.com/en"),
        ("Vast.ai host guide", "https://docs.vast.ai/documentation/host/hosting-overview"),
        ("LoadTeam", "https://www.loadteam.com/"),
        ("BOINC", "https://boinc.berkeley.edu/"),
    ];

    /// <summary>A month of idle hours (<see cref="DefaultHoursAway"/> a day) on this card, after its electricity.</summary>
    private static double IdleMonth(double perDay, double watts, double pricePerKwh) =>
        (perDay - watts * 24 / 1000 * pricePerKwh) * DefaultHoursAway / 24 * 30;

    private static string IdleMonthText(double month) => month switch
    {
        <= 0 => "waits",
        < 1 => "under $1",
        _ => UsdWhole(month),
    };

    /// <param name="sharing">Internet sharing's figure for the visitor's country (<see cref="SharingFor"/>).</param>
    public static string EarnGuide(FeePolicy fees, IReadOnlyList<CardEarnings> earnings, DateTimeOffset? pricesAt, SharingFigure sharing,
        IEnumerable<string> legalLinks, string baseUrl)
    {
        var fee = Percent(fees.FeePercent);
        var asOf = pricesAt?.UtcDateTime.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        var picks = new[] { "rtx5090", "rtx4090", "rtx5080", "rtx4070", "rtx3080", "rtx3060" }
            .Select(id => MiningCardList.First(c => c.Id == id))
            .Select(c => (Card: c, PerDay: PearlPerDay(c, earnings))).Where(c => c.PerDay is not null)
            .Select(c => (c.Card, PerDay: c.PerDay!.Value)).OrderByDescending(c => c.PerDay).ToList();
        var fast = picks.FirstOrDefault(c => c.Card.Id == "rtx4090");
        var modest = picks.FirstOrDefault(c => c.Card.Id == "rtx3060");
        var sharingText = sharing.IsReal
            ? $"a median of {UsdWhole(sharing.PerDay * 30)} a month on Otium computers in {E(sharing.CountryName)}"
            : $"an estimated {SharingDayRange(sharing)} a day";

        static string At(double perDay, double watts, double price) => IdleMonth(perDay, watts, price) switch
        {
            <= 0 => "nothing, because its power costs more than it earns",
            < 1 => "under $1 a month",
            var m => $"about {UsdWhole(m)} a month",
        };

        var answer = fast.Card is null || modest.Card is null
            ? "How much depends almost entirely on your graphics card and your electricity price."
            : $"At today's prices, a PC with an RTX 4090 left alone {DefaultHoursAway} hours a day earns <strong>{At(fast.PerDay, fast.Card.Watts, DefaultPricePerKwh)}</strong> after electricity at {Kwh(DefaultPricePerKwh)}. One with an RTX 3060 earns {At(modest.PerDay, modest.Card.Watts, DefaultPricePerKwh)}.";
        var table = picks.Count == 0
            ? """<p>Today's coin prices aren't available right now. <a href="/mining">The graphics card list</a> shows typical speeds and power.</p>"""
            : $"""
                      <div class="real-cards">
                        <table>
                          <caption>A month of idle time, {DefaultHoursAway} hours a day, after electricity</caption>
                          <thead><tr><th scope="col">Graphics card</th>{string.Concat(GuidePrices.Select(p => $"<th scope=\"col\">{(p == 0 ? "Free power" : Kwh(p))}</th>"))}</tr></thead>
                          <tbody>{string.Concat(picks.Select(c => $"""<tr><th scope="row"><a href="/mining/{c.Card.Slug}">{E(c.Card.Name)}</a></th>{string.Concat(GuidePrices.Select(p => $"<td>{IdleMonthText(IdleMonth(c.PerDay, c.Card.Watts, p))}</td>"))}</tr>"""))}</tbody>
                        </table>
                        <p class="footnote">Mining Pearl at today's price{(asOf is null ? "" : $" ({asOf})")}, after the mining software's, the pool's and Otium's fees. "Waits" means the power would cost more than the mining earns, so Otium doesn't run. <a href="/mining">Every card</a></p>
                      </div>
              """;

        // What a day of idle hours costs and earns on the fast card, worked through so people can redo it with their own numbers.
        var example = "";
        if (fast.Card is { } card)
        {
            var kwh = card.Watts / 1000 * DefaultHoursAway;
            var cost = kwh * DefaultPricePerKwh;
            var earned = fast.PerDay * DefaultHoursAway / 24;
            example = $"""<p>An example: an {E(card.Name)} uses {card.Watts:0} W while it mines, so {DefaultHoursAway} hours take {kwh.ToString("0.0", CultureInfo.InvariantCulture)} kWh. At {Kwh(DefaultPricePerKwh)} that's {Usd(cost)} of electricity. It earns about {Usd(earned)} in the same hours today, {(earned > cost ? $"which leaves {Usd(earned - cost)}" : "less than its power costs, so it isn't worth running")}.</p>""";
        }

        (string Question, string AnswerHtml)[] questions =
        [
            ("Can I make money with my PC while I'm not using it?", $"""Yes, if it has a gaming graphics card and your electricity isn't too expensive. The card can mine or run paid jobs while you're away. {answer}"""),
            ("Can I earn money with a laptop or a PC without a graphics card?", $"""A little. A processor on its own earns only cents a day. Sharing internet bandwidth doesn't need a graphics card, so it's usually the bigger part on such a computer: {sharingText}. <a href="/sell-bandwidth">How sharing bandwidth works</a>"""),
            ("Does leaving my computer on all night cost more than it earns?", """It can. Work it out from your graphics card's watts, the hours and your price per kWh, as above. Otium does this for you and stops mining whenever power would cost more than it earns."""),
            ("Which apps pay in PayPal instead of crypto?", """Salad lets you spend its points on PayPal cash in supported countries, and LoadTeam pays to PayPal from $1. Otium pays in crypto only, to your own wallet; the default is USDT, which is worth about a dollar."""),
            ("Is it really passive income?", """Mostly. After the setup it runs by itself, but the amount changes with coin prices and demand, and it's extra money rather than a wage. Be careful with any app that promises a fixed income or asks you to pay before you can earn."""),
        ];

        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><span aria-current="page">Earn money with an idle computer</span></nav>
                    <div class="panel">
                      <span class="label">Guide</span>
                      <h1 class="mt-14">How to earn money with your idle computer</h1>
                      <p class="lead">Your computer's idle power is worth money if it has a gaming graphics card: it can mine, or run paid jobs for other people, while you sleep or work. That makes it one of the few kinds of passive income you may already own the equipment for. {answer}</p>
                      <p>Without a gaming graphics card, the processor earns cents a day and sharing unused internet bandwidth adds {sharingText}, less when buyers use your connection little. See our guides for <a href="/mining/laptops">laptop mining</a>, <a href="/mining/cpu">CPU mining</a> and <a href="/mining/amd">AMD Radeon cards</a>.</p>
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/mining">What your card earns</a></div>
                      <p class="fine">We make Otium, one of the apps below. Where another app suits you better, this page says so.</p>
                    </div>
                    <div class="panel wide">
                      <h2>What idle computer power earns today</h2>
                      <p>Most guides quote earnings before electricity. This is what's left after it.</p>
            {table}
                    </div>
                    <div class="panel wide">
                      <h2>Ways to make money with an idle PC</h2>
                      <div class="real-cards compare">
                      <table>
                        <thead><tr><th scope="col">Way</th><th scope="col">What your computer does</th><th scope="col">What you need</th><th scope="col">How you're paid</th></tr></thead>
                        <tbody>
                          <tr><th scope="row">Mining<br><small>Otium, NiceHash, IdleShare</small></th><td>Works for a mining pool, which pays for each share of work. It can stop the moment you need the PC.</td><td>A gaming graphics card, best an NVIDIA one with 8 GB or more.</td><td>In crypto. Otium: to your own wallet, no account. NiceHash: to a NiceHash account with ID checks. IdleShare: a 10-seat pilot that keeps 20%, with no installer out yet. Otium next to <a href="/compare/nicehash">NiceHash</a> and <a href="/compare/idleshare">IdleShare</a></td></tr>
                          <tr><th scope="row">AI and other jobs<br><small>Salad, GamerHash</small></th><td>Runs jobs for the app's customers, so pay follows how much work they send.</td><td>Salad: Windows 10 or 11. GamerHash: an NVIDIA card.</td><td>Salad: points for PayPal cash, gift cards or games. GamerHash: a balance for its store, or USDC. Otium next to <a href="/compare/salad">Salad</a></td></tr>
                          <tr><th scope="row">Renting out the whole PC<br><small>Vast.ai</small></th><td>Customers rent the machine at a price you set.</td><td>Ubuntu Linux, open network ports, and a PC you can leave on: Vast.ai asks hosts to plan for 100% uptime during a rental.</td><td>By the customers, through Vast.ai. It suits a spare machine better than the PC you use.</td></tr>
                          <tr><th scope="row">Small background jobs<br><small>LoadTeam</small></th><td>Runs small jobs one after another.</td><td>Windows or Linux.</td><td>PayPal, from $1.</td></tr>
                          <tr><th scope="row">Sharing bandwidth<br><small>Otium, Honeygain, Grass</small></th><td>Passes on other people's web requests, which then come from your internet address.</td><td>Any computer, and an internet provider that allows it.</td><td>Usually small amounts. <a href="/sell-bandwidth">What it pays, and the risks</a></td></tr>
                          <tr><th scope="row">Volunteer computing<br><small>BOINC</small></th><td>Runs calculations for scientific research.</td><td>Almost any computer.</td><td>It doesn't pay. It's here because it's a good use of idle time.</td></tr>
                        </tbody>
                      </table>
                      <p class="footnote">From each app's own pages, checked {GuideChecked}: {string.Join(" · ", GuideSources.Select(s => $"""<a href="{E(s.Url)}" rel="nofollow">{E(s.Text)}</a>"""))}. The comparison pages list their own sources.</p>
                      </div>
                    </div>
                    <div class="panel">
                      <h2>Will it cost more than it earns?</h2>
                      <p>Watts ÷ 1,000 × hours × your price per kWh is what the graphics card's electricity costs.</p>
                      {example}
                      <p>If your computer would otherwise be asleep, the rest of it uses some power too. A plug-in power meter shows the real total. If electricity is included in your rent, check that your landlord is fine with it.</p>
                    </div>
                    <div class="panel">
                      <h2>How to start with Otium</h2>
                      <ol class="pay-steps">
                        <li><strong><a href="/download">Download it</a></strong> for Windows, macOS or Linux.</li>
                        <li><strong>Pick a coin and paste your wallet address.</strong> USDT, BTC, LTC, BNB, SOL, TRX, ETH or XMR.</li>
                        <li><strong>Run the two-minute test.</strong> It shows what your own PC earns after fees and electricity, before you decide.</li>
                        <li><strong>Walk away.</strong> It starts after three minutes without mouse or keyboard, and stops within a second when you're back.</li>
                      </ol>
                      <p>Otium is free to install and takes {fee} of mining time. <a href="/#fees">Every fee</a></p>
                    </div>
                    <div class="panel">
                      <h2>Before you leave it running</h2>
                      <ul>
                        <li><strong>Use a computer that's yours.</strong> Mining on a work or school PC without permission can get you into trouble.</li>
                        <li><strong>Expect an antivirus warning.</strong> Antivirus tools flag every miner. <a href="/antivirus">Why, and how to allow it</a></li>
                        <li><strong>It makes heat and some noise,</strong> like a long gaming session. Give the PC air.</li>
                        <li><strong>Earnings move with coin prices.</strong> Today's figure isn't a promise for next month.</li>
                        <li><strong>It may be taxable.</strong> Many countries tax mining income, so check your own rules.</li>
                      </ul>
                    </div>
                    <div class="panel">
                      <h2>Questions</h2>
                      <div class="faq">{string.Concat(questions.Select(q => $"<details><summary>{E(q.Question)}</summary><p>{q.AnswerHtml}</p></details>"))}</div>
                    </div>
                  </div>
                </section>
            """;
        var root = baseUrl.TrimEnd('/');
        var title = "How to earn money with your idle computer | Otium";
        var description = "What idle CPU and GPU power really earns today, after electricity, and the ways to make passive income with a PC while you're not using it.";
        var modified = (pricesAt?.UtcDateTime ?? new DateTime(2026, 12, 19)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return Layout(title, description,
            body, legalLinks, "/download", baseUrl, GuidePath,
            head: JsonLd(
                Breadcrumbs(root, ("Otium", "/"), ("Earn money with an idle computer", GuidePath)),
                Article(root, title, description, GuidePath, "2026-12-19", modified),
                FaqPage(questions)));
    }
}
