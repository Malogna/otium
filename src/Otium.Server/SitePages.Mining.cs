using System.Globalization;
using System.Text.Json.Nodes;
using Otium.Core.Fees;

namespace Otium.Server;

/// <summary>
/// "What each graphics card earns mining": a page per card that mines Pearl (/mining/rtx-4090) and one comparing them all
/// (/mining), from the same live earnings and typical speeds as the front page's estimate. These answer what people
/// search for before they'd ever hear of Otium ("rtx 3080 mining profitability"), so they lead with the numbers and keep
/// to what the data says: before electricity unless a price is named, after every fee.
/// </summary>
internal static partial class SitePages
{
    /// <summary>Electricity prices the card pages work their earnings out at, in $/kWh.</summary>
    private static readonly double[] TablePrices = [0.05, 0.10, 0.15, 0.20, 0.30, 0.40];

    /// <summary>A card with a mining page: NVIDIA cards with enough graphics memory for Pearl.</summary>
    private sealed record MiningCardInfo(string Slug, string Id, string Name, string Group, int MemoryGb, double PearlTh, double Watts);

    private static readonly MiningCardInfo[] MiningCardList = Cards
        .Where(c => c.PearlTh > 0 && c.MemoryGb >= PearlMinMemoryGb && c.Id.StartsWith("rtx", StringComparison.Ordinal))
        .Select(c => new MiningCardInfo(c.Name.ToLowerInvariant().Replace(' ', '-'), c.Id, c.Name, c.Group, c.MemoryGb, c.PearlTh, c.PearlW))
        .ToArray();

    /// <summary>
    /// Cards whose pages Google crawled in October 2026 and declined to index ("Crawled – currently not indexed" in Search
    /// Console, no impressions since). 31 pages with the same text and different numbers were over half the site, so these
    /// are kept out of Google and the sitemap, and the rest can count for more. They still work, /mining links them, and
    /// other search engines may index them. Take a card out of this list to offer its page to Google again.
    /// </summary>
    private static readonly HashSet<string> NotForGoogle =
    [
        "rtx5070ti", "rtx5070", "rtx5060ti", "rtx5060", "rtx4080", "rtx4070ti", "rtx4060ti", "rtx3090ti", "rtx3090",
        "rtx3080ti", "rtx3070ti", "rtx3070", "rtx2080ti", "rtx2080", "rtx2070",
    ];

    /// <summary>The mining pages' paths for the sitemap: the comparison, and the cards offered to every search engine.</summary>
    public static IEnumerable<string> MiningPaths =>
        MiningCardList.Where(c => !NotForGoogle.Contains(c.Id)).Select(c => $"/mining/{c.Slug}").Prepend("/mining");

    /// <summary>The card's page address ("rtx-4090") for an address or card id ("rtx4090"), or null for no such card.</summary>
    public static string? MiningSlug(string requested) =>
        MiningCardList.FirstOrDefault(c => c.Slug == requested.ToLowerInvariant() || c.Id == requested.ToLowerInvariant())?.Slug;

    /// <summary>A card's Pearl earnings per day today (after fees, before electricity), or null when it isn't mined or prices are unknown.</summary>
    private static double? PearlPerDay(MiningCardInfo card, IReadOnlyList<CardEarnings> earnings) =>
        earnings.FirstOrDefault(e => e.Id == card.Id)?.Coins.FirstOrDefault(c => c.Coin == "Pearl")?.UsdPerDay;

    /// <summary>The electricity price at which a day's mining around the clock earns exactly its power.</summary>
    private static double BreakEven(double perDay, double watts) => perDay / (watts * 24 / 1000);

    private static string Kwh(double price) => "$" + price.ToString("0.00", CultureInfo.InvariantCulture) + "/kWh";

    private static string SignedUsd(double value) => value < 0 ? "−" + Usd(-value) : Usd(value);

    private static string SignedUsdWhole(double value) => Math.Round(value) < 0 ? "−" + UsdWhole(-value) : UsdWhole(value);

    private static string Th(double th) => th.ToString("0", CultureInfo.InvariantCulture) + " TH/s";

    /// <summary>"Speed and power": where the figures come from, the same for every mining page.</summary>
    private static string Method(string cardName, string fee) => $"""
        <p>Speed and power are typical tuned figures from WhatToMine for {cardName}. Earnings use today's Pearl price and
        network difficulty, which Otium's server checks every few minutes, less the fees of the mining software, the pool
        and Otium ({fee} of mining time). Per-day figures are before electricity unless a price is named. The app measures your own
        card's speed and power before you start, so your numbers may differ a little.</p>
        """;

    /// <summary>One card's mining page, for a slug from <see cref="MiningSlug"/>.</summary>
    public static string MiningCard(string slug, FeePolicy fees, IReadOnlyList<CardEarnings> earnings, DateTimeOffset? pricesAt,
        string? visitorCountry, IEnumerable<string> legalLinks, string baseUrl)
    {
        var card = MiningCardList.First(c => c.Slug == slug);
        var name = card.Name;
        var fee = Percent(fees.FeePercent);
        var perDay = PearlPerDay(card, earnings);
        var kwhPerDay = card.Watts * 24 / 1000;
        var (price, country) = PriceFor(visitorCountry);
        var asOf = pricesAt?.UtcDateTime.ToString("d MMMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

        string lead, facts = "", table = "";
        var questions = new List<(string Question, string AnswerHtml)>();
        if (perDay is { } day)
        {
            var breakEven = BreakEven(day, card.Watts);
            var local = day - kwhPerDay * price;
            var otiumMonth = Math.Max(0, local) * DefaultHoursAway / 24 * 30;
            lead = $"""About <strong>{Usd(day)} a day</strong> mining Pearl at today's prices, around the clock and before electricity: <strong>{UsdWhole(day * 30)} a month</strong>, after the mining software's, the pool's and Otium's fees.""";
            facts = $"""
                      <dl class="card-facts">
                        <div><dt>Speed</dt><dd>{Th(card.PearlTh)}</dd></div>
                        <div><dt>Power</dt><dd>{card.Watts:0} W</dd></div>
                        <div><dt>Breaks even at</dt><dd>{Kwh(breakEven)}</dd></div>
                        <div><dt>At {Kwh(price)}{(country is null ? "" : $" <small>typical in {E(country)}</small>")}</dt><dd>{(local > 0 ? $"{UsdWhole(otiumMonth)} a month" : "Otium waits")}<small>{(local > 0 ? $"mining while you're away, {DefaultHoursAway} h a day" : "power would cost more than it earns")}</small></dd></div>
                      </dl>
                """;
            var rows = string.Concat(TablePrices.Select(p =>
            {
                var net = day - kwhPerDay * p;
                var otium = net > 0 ? UsdWhole(net * DefaultHoursAway / 24 * 30) : "waits";
                return $"<tr><th scope=\"row\">{Kwh(p)}</th><td>{SignedUsd(net)}</td><td>{SignedUsdWhole(net * 30)}</td><td>{otium}</td></tr>";
            }));
            table = $"""
                    <div class="panel real-cards">
                      <table>
                        <caption>{E(name)} after electricity</caption>
                        <thead><tr><th scope="col">Electricity</th><th scope="col">Per day, 24 h</th><th scope="col">Per month, 24 h</th><th scope="col">With Otium, {DefaultHoursAway} h a day</th></tr></thead>
                        <tbody>{rows}</tbody>
                      </table>
                      <p class="footnote">Today's Pearl price{(asOf is null ? "" : $" ({asOf})")}, {card.Watts:0} W for every hour mined. Otium never mines at a loss: it waits whenever power would cost more than mining earns, and counts only the hours you're away.</p>
                    </div>
                """;
            questions.Add(($"Is mining with an {name} worth it?",
                $"At today's prices an {name} earns about {Usd(day)} a day mining Pearl, before electricity. It uses about {kwhPerDay.ToString("0.0", CultureInfo.InvariantCulture)} kWh over 24 hours, so it earns more than its power costs as long as electricity is under {Kwh(breakEven)}. Otium checks that for you and waits whenever power would cost more than mining earns."));
        }
        else
        {
            lead = earnings.Count == 0
                ? "Today's coin prices aren't available right now, so there's no figure for today. The typical speed and power are below, and the app always measures your own card before you start."
                : $"Otium isn't mining Pearl on the {E(name)} at the moment, so there's no figure for today.";
            facts = $"""
                      <dl class="card-facts">
                        <div><dt>Speed</dt><dd>{Th(card.PearlTh)}</dd></div>
                        <div><dt>Power</dt><dd>{card.Watts:0} W</dd></div>
                        <div><dt>Graphics memory</dt><dd>{card.MemoryGb} GB</dd></div>
                      </dl>
                """;
        }
        questions.Add(($"How much power does an {name} use mining?",
            $"About {card.Watts:0} W tuned, as WhatToMine lists it: {kwhPerDay.ToString("0.0", CultureInfo.InvariantCulture)} kWh over 24 hours. Otium measures your own card's speed and power before you start."));
        questions.Add(($"Can I still game on my {name}?",
            "Yes. By default Otium only mines while you're away, and stops within a second when you touch the mouse or keyboard, so games and work get the whole card."));

        var siblings = MiningCardList.Where(c => c.Group == card.Group && c != card).ToList();
        var others = siblings.Count == 0 ? "" : $"""
                    <div class="panel">
                      <h2>Other {E(card.Group)} cards</h2>
                      <ul class="card-links">{string.Concat(siblings.Select(c => $"""<li><a href="/mining/{c.Slug}">{E(c.Name)}</a>{(PearlPerDay(c, earnings) is { } d ? $" <span>{Usd(d)} a day</span>" : "")}</li>"""))}</ul>
                      <p><a href="/mining">Compare every card</a></p>
                    </div>
            """;

        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><a href="/mining">GPU mining</a><span aria-hidden="true">/</span><span aria-current="page">{E(name)}</span></nav>
                    <div class="panel">
                      <span class="label">{E(card.Group)} · NVIDIA · {card.MemoryGb} GB</span>
                      <h1 class="mt-14">What an {E(name)} earns mining today</h1>
                      <p class="lead">{lead}</p>
            {facts}
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/mining">Compare every card</a></div>
                    </div>
            {table}
                    <div class="panel">
                      <h2>Why Pearl</h2>
                      <p>Pearl is a proof-of-useful-work coin: mining it means multiplying large matrices, the operation AI models are built from, which is why NVIDIA cards with tensor cores mine it best. Otium mines it while you're away and has it paid to your own wallet in the coin you choose. <a href="/pearl">What is Pearl?</a></p>
                      {Method($"the {E(name)}", fee)}
                    </div>
                    <div class="panel">
                      <h2>Questions</h2>
                      <div class="faq">{string.Concat(questions.Select(q => $"<details><summary>{E(q.Question)}</summary><p>{E(q.AnswerHtml)}</p></details>"))}</div>
                    </div>
            {others}
                  </div>
                </section>
            """;

        var title = $"{name} mining profitability today | Otium";
        var description = perDay is { } d1
            ? $"{name} mining: about {Usd(d1)} a day at today's prices, after every fee and before electricity ({Th(card.PearlTh)}, {card.Watts:0} W). Breaks even at {Kwh(BreakEven(d1, card.Watts))}."
            : $"What an {name} earns mining Pearl: typical speed ({Th(card.PearlTh)}) and power ({card.Watts:0} W), with live earnings after every fee.";
        var root = baseUrl.TrimEnd('/');
        var head = JsonLd(
            Breadcrumbs(root, ("Otium", "/"), ("GPU mining", "/mining"), (name, $"/mining/{card.Slug}")),
            FaqPage(questions));
        if (NotForGoogle.Contains(card.Id))
            head += """<meta name="googlebot" content="noindex, follow">""";
        return Layout(title, description, body, legalLinks, "/download", baseUrl, $"/mining/{card.Slug}", head: head,
            image: MiningPreviewImage(card.Slug));
    }

    /// <summary>
    /// A mining page's link-preview picture (Site/previews/{slug}.jpg, or mining.jpg for the comparison) and what it
    /// says, or null to use the site's own. tools/render-site-previews.ps1 draws them from <see cref="PreviewTemplate"/>.
    /// </summary>
    private static (string Path, string Alt)? MiningPreviewImage(string? slug)
    {
        var file = $"previews/{slug ?? "mining"}.jpg";
        if (SiteAssets.Find(file) is null)
            return null;
        var card = MiningCardList.FirstOrDefault(c => c.Slug == slug);
        return (SiteAssets.Url(file), card is null
            ? "What every graphics card earns mining, on otium.lol"
            : $"{card.Name}: {Th(card.PearlTh)}, {card.Watts:0} W. What it earns mining today, on otium.lol");
    }

    /// <summary>
    /// The 1200×630 page a mining page's preview picture is screenshotted from, in the site's fonts and colours (served
    /// only in development, at /dev/preview/mining/{slug}). Speed, power and memory don't change, so the picture can
    /// be drawn once; today's figure travels in the page's title and description instead.
    /// </summary>
    public static string? PreviewTemplate(string? slug)
    {
        string kicker, title, line, facts;
        if (slug is null)
        {
            (kicker, title, line) = ("GPU mining", "What every graphics card earns", "Mining profitability, today");
            facts = $"<span><b>●</b>{MiningCardList.Length} NVIDIA cards</span><span><b>●</b>Today's prices</span><span><b>●</b>After every fee</span>";
        }
        else if (MiningCardList.FirstOrDefault(c => c.Slug == slug) is { } card)
        {
            (kicker, title, line) = ($"GPU mining · {card.Group}", card.Name, "What it earns mining today");
            facts = $"<span><b>●</b>{Th(card.PearlTh)}</span><span><b>●</b>{card.Watts:0} W</span><span><b>●</b>{card.MemoryGb} GB</span><span><b>●</b>Pearl, paid in your coin</span>";
        }
        else
            return null;
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><title>{{E(title)}}</title>
            <link rel="stylesheet" href="{{SiteAssets.Url("preview.css")}}"></head>
            <body><div class="glow"></div><div class="glow2"></div>
            <div class="wrap">
              <div class="brand"><img src="{{SiteAssets.Url("otium.svg")}}" alt="">Otium</div>
              <div class="kicker">{{E(kicker)}}</div>
              <h1{{(title.Length > 20 ? " class=\"long\"" : "")}}>{{E(title)}}</h1>
              <div><span class="line">{{E(line)}}</span></div>
              <div class="facts">{{facts}}</div>
            </div>
            <div class="url">otium.lol</div>
            </body></html>
            """;
    }

    /// <summary>The cards the front page links to by name, so search engines see their pages as important.</summary>
    private static readonly string[] PopularCards = ["rtx4090", "rtx5090", "rtx5080", "rtx4070", "rtx3080", "rtx3060ti", "rtx3060"];

    /// <summary>"Popular cards today": each links its page, with today's earnings when prices are known.</summary>
    internal static string PopularCardsStrip(IReadOnlyList<CardEarnings> earnings)
    {
        var links = PopularCards.Select(id => MiningCardList.First(c => c.Id == id)).Select(c =>
            $"""<a href="/mining/{c.Slug}">{E(c.Name)}{(PearlPerDay(c, earnings) is { } d ? $"<span>{Usd(d)}/day</span>" : "")}</a>""");
        return $"""
                <nav class="popular" aria-label="What popular graphics cards earn">
                  <div class="wrap"><span class="label">Popular cards today</span>{string.Concat(links)}<a class="all" href="/mining">Every card</a></div>
                </nav>
            """;
    }

    /// <summary>The comparison: every card's speed, power, earnings today and break-even price, best-paying first.</summary>
    public static string MiningIndex(FeePolicy fees, IReadOnlyList<CardEarnings> earnings, DateTimeOffset? pricesAt,
        IEnumerable<string> legalLinks, string baseUrl)
    {
        var fee = Percent(fees.FeePercent);
        var asOf = pricesAt?.UtcDateTime.ToString("d MMMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var cards = MiningCardList.Select(c => (Card: c, PerDay: PearlPerDay(c, earnings)))
            .OrderByDescending(c => c.PerDay ?? -1).ToList(); // a stable sort: without prices, the list's own order
        var rows = string.Concat(cards.Select(c => c.PerDay is { } day
            ? $"""<tr><th scope="row"><a href="/mining/{c.Card.Slug}">{E(c.Card.Name)}</a></th><td>{Th(c.Card.PearlTh)}</td><td>{c.Card.Watts:0} W</td><td>{Usd(day)}</td><td>{UsdWhole(day * 30)}</td><td>{Kwh(BreakEven(day, c.Card.Watts))}</td></tr>"""
            : $"""<tr><th scope="row"><a href="/mining/{c.Card.Slug}">{E(c.Card.Name)}</a></th><td>{Th(c.Card.PearlTh)}</td><td>{c.Card.Watts:0} W</td><td>–</td><td>–</td><td>–</td></tr>"""));
        var best = cards.FirstOrDefault(c => c.PerDay is not null);
        var lead = best.PerDay is { } top
            ? $"Today's earnings for {cards.Count} NVIDIA graphics cards mining Pearl, after every fee and before electricity. The {E(best.Card.Name)} leads at {Usd(top)} a day."
            : $"Typical speed and power for {cards.Count} NVIDIA graphics cards mining Pearl. Today's coin prices aren't available right now, so there are no earnings figures.";

        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><span aria-current="page">GPU mining</span></nav>
                    <div class="panel">
                      <span class="label">GPU mining</span>
                      <h1 class="mt-14">What every graphics card earns mining today</h1>
                      <p class="lead">{lead}</p>
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/#earnings">Estimate for your PC</a></div>
                    </div>
                    <div class="panel real-cards wide">
                      <table>
                        <caption>Pearl mining, around the clock</caption>
                        <thead><tr><th scope="col">Graphics card</th><th scope="col">Speed</th><th scope="col">Power</th><th scope="col">Per day</th><th scope="col">Per month</th><th scope="col">Breaks even at</th></tr></thead>
                        <tbody>{rows}</tbody>
                      </table>
                      <p class="footnote">{(asOf is null ? "" : $"Today's Pearl price ({asOf}). ")}"Breaks even at" is the electricity price where a day's mining earns exactly what its power costs: below it, the card earns more than it uses. Cards with less than {PearlMinMemoryGb} GB of graphics memory can't mine Pearl.</p>
                    </div>
                    <div class="panel">
                      <h2>How these numbers are worked out</h2>
                      {Method("each card", fee)}
                      <p>AMD cards: the mining software runs Pearl on recent ones too, and Otium tests it on yours. If the pool doesn't accept an AMD card's work, Otium moves it to the next coin that pays more than its power, so they aren't in this table.</p>
                    </div>
                    <div class="panel">
                      <h2>Guides by hardware</h2>
                      <ul class="card-links">
                        <li><a href="/mining/laptops">Laptop mining</a> <span>Battery protection, heat and realistic speeds</span></li>
                        <li><a href="/mining/cpu">CPU mining</a> <span>Monero (RandomX), XMRig and free-power setups</span></li>
                        <li><a href="/mining/amd">AMD Radeon cards</a> <span>Pearl, Quantus and automatic failover</span></li>
                      </ul>
                    </div>
                  </div>
                </section>
            """;
        var description = best.PerDay is { } t
            ? $"What {cards.Count} NVIDIA graphics cards earn mining today, after every fee, and the power price each breaks even at. The {best.Card.Name} leads at {Usd(t)} a day."
            : $"GPU mining profitability: typical speed and power for {cards.Count} NVIDIA cards mining Pearl, with live earnings after every fee.";
        var root = baseUrl.TrimEnd('/');
        return Layout("GPU mining profitability: what each graphics card earns today", description, body, legalLinks, "/download",
            baseUrl, "/mining", head: JsonLd(Breadcrumbs(root, ("Otium", "/"), ("GPU mining", "/mining"))), image: MiningPreviewImage(null));
    }

    /// <summary>Laptop mining guide (/mining/laptops): heat, battery safety and realistic expectations for laptops.</summary>
    public static string LaptopMining(FeePolicy fees, IEnumerable<string> legalLinks, string baseUrl)
    {
        var fee = Percent(fees.FeePercent);
        (string Question, string AnswerHtml)[] questions =
        [
            ("Is mining on a laptop safe?", "Only if temperatures stay controlled and the laptop runs on mains power with clear airflow. Otium eases off when a card's fan stays at 65% or more or temperature hits 78 °C, and never keeps a laptop awake while it's on battery."),
            ("How much does a gaming laptop earn compared to a desktop?", "Usually less than the desktop card with the same name, because laptop GPUs run at lower power limits (often 60–140 W). Otium runs a two-minute test on your own machine to measure its real speed and power before estimating."),
            ("Should I mine with a laptop that has no dedicated GPU?", "CPU-only mining typically earns only cents a day. On a laptop without a dedicated graphics card, optional internet sharing is usually the bigger share of earnings. <a href=\"/sell-bandwidth\">How sharing bandwidth works</a>"),
            ("Will mining drain my laptop battery?", "No. Otium pauses sleep prevention on battery and lets the computer rest normally. Leave the laptop plugged in on a hard, ventilated surface if you want it to earn overnight."),
        ];
        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><a href="/mining">GPU mining</a><span aria-hidden="true">/</span><span aria-current="page">Laptop mining</span></nav>
                    <div class="panel">
                      <span class="label">Laptops</span>
                      <h1 class="mt-14">Mining on a laptop while you're away</h1>
                      <p class="lead">Gaming laptops with RTX 3060, 3070, 3080 or 4060 Laptop GPUs can earn money overnight, but they have tighter cooling than desktops. Otium is built to stay quiet, stop on battery, and pause the moment you open the lid or move the mouse.</p>
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/mining">Desktop card earnings</a></div>
                    </div>
                    <div class="panel">
                      <h2>What to expect on a laptop</h2>
                      <ul>
                        <li><strong>Lower wattage, lower earnings:</strong> mobile GPUs share a name with desktop cards but use far less power. Treat desktop numbers as an upper bound and trust Otium's two-minute test on your actual machine.</li>
                        <li><strong>Automatic quiet fans:</strong> with GPU optimization enabled, Otium steps down intensity (or power limit where supported) when fan speed stays at 65% or more or temperature stays at 78 °C or higher, and steps back up once cool.</li>
                        <li><strong>Battery protection:</strong> Otium only keeps the computer awake while earning on mains power. On battery it never blocks sleep.</li>
                        <li><strong>Keep vents clear:</strong> avoid leaving a mining laptop on a bed or sofa. A flat desk or cooling stand keeps temperatures and noise down.</li>
                      </ul>
                    </div>
                    <div class="panel">
                      <h2>Thin-and-light laptops without a gaming GPU</h2>
                      <p>If your laptop only has integrated graphics, mining runs on the processor alone and usually earns pennies a day (often less than electricity unless power is included in your rent). Optional bandwidth sharing runs alongside with almost no heat or fan noise. <a href="/mining/cpu">More on CPU mining</a> · <a href="/sell-bandwidth">Selling unused bandwidth</a></p>
                      <p class="muted">Otium takes {fee} of mining time and pays straight to your own wallet.</p>
                    </div>
                    <div class="panel">
                      <h2>Questions</h2>
                      <div class="faq">{string.Concat(questions.Select(q => $"<details><summary>{E(q.Question)}</summary><p>{q.AnswerHtml}</p></details>"))}</div>
                    </div>
                  </div>
                </section>
            """;
        var root = baseUrl.TrimEnd('/');
        var desc = "Can you mine on a laptop? Realistic RTX Laptop GPU earnings, quiet-fan thermal limits, battery protection, and how Otium earns safely while you're away.";
        return Layout("Laptop mining: realistic earnings, heat and battery safety | Otium", desc, body, legalLinks, "/download",
            baseUrl, "/mining/laptops",
            head: JsonLd(
                Breadcrumbs(root, ("Otium", "/"), ("GPU mining", "/mining"), ("Laptop mining", "/mining/laptops")),
                Article(root, "Laptop mining: realistic earnings, heat and battery safety", desc, "/mining/laptops", "2026-12-20", "2026-12-20"),
                FaqPage(questions)),
            image: MiningPreviewImage(null));
    }

    /// <summary>CPU / Monero idle mining guide (/mining/cpu): honest earnings, XMRig setup and US routing.</summary>
    public static string CpuMining(FeePolicy fees, IEnumerable<string> legalLinks, string baseUrl)
    {
        var fee = Percent(fees.FeePercent);
        (string Question, string AnswerHtml)[] questions =
        [
            ("Is CPU mining worth it in 2026?", "Usually only when electricity is free or included in your rent, or as a small extra alongside a GPU or bandwidth sharing. Most desktop and laptop processors earn only cents a day mining RandomX."),
            ("What software does Otium use for CPU mining?", "Otium downloads the official open-source XMRig release, verifies its SHA-256 fingerprint, and runs RandomX only while you're away. On Windows, Settings includes a one-click option to enable large memory pages, which XMRig reports can speed up RandomX by up to 50%."),
            ("How do US users get paid for CPU mining?", "Because unMineable doesn't serve US residents, Otium routes US computers to MoneroOcean and pays straight to your own Monero (XMR) address."),
            ("Why does Otium sometimes turn off my CPU automatically?", "During the first two-minute test, if your graphics card earns at least ten times what your processor would, Otium switches the processor off to save heat and electricity. You can turn it back on anytime in Settings."),
        ];
        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><a href="/mining">GPU mining</a><span aria-hidden="true">/</span><span aria-current="page">CPU mining</span></nav>
                    <div class="panel">
                      <span class="label">CPU · Monero (RandomX)</span>
                      <h1 class="mt-14">CPU mining with your idle processor</h1>
                      <p class="lead">Every PC has a processor, and Monero's RandomX algorithm is designed to run on ordinary CPUs. The honest truth: earnings are small — typically cents a day — so Otium checks your electricity price and pauses whenever power would cost more than mining earns.</p>
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/sell-bandwidth">Add bandwidth sharing</a></div>
                    </div>
                    <div class="panel">
                      <h2>How Otium runs CPU mining</h2>
                      <ul>
                        <li><strong>Open-source XMRig:</strong> downloaded straight from XMRig's official GitHub release and checked against a pinned SHA-256 hash before every launch.</li>
                        <li><strong>Large memory pages:</strong> on Windows, Settings offers a one-time administrator prompt to grant "Lock pages in memory" so XMRig can run faster after your next sign-in.</li>
                        <li><strong>Paid in your coin:</strong> outside the US, unMineable converts RandomX work into USDT, BTC, LTC, BNB, SOL, TRX, ETH or XMR. In the US, MoneroOcean pays XMR directly.</li>
                        <li><strong>Stops the moment you're back:</strong> CPU mining starts after 3 minutes idle and pauses within a second when you move the mouse or type.</li>
                      </ul>
                      <p class="muted">CPU mining uses {fee} of mining time for Otium, XMRig's 1% developer fee, and unMineable's 0.75% pool fee with Otium's referral code (3.75% total).</p>
                    </div>
                    <div class="panel">
                      <h2>When CPU mining makes sense</h2>
                      <p>CPU mining pairs best with electricity included in your rent, solar surplus, or an already-idle PC running <a href="/sell-bandwidth">bandwidth sharing</a>. If you have a modern gaming graphics card, <a href="/mining">GPU mining</a> usually earns far more.</p>
                    </div>
                    <div class="panel">
                      <h2>Questions</h2>
                      <div class="faq">{string.Concat(questions.Select(q => $"<details><summary>{E(q.Question)}</summary><p>{q.AnswerHtml}</p></details>"))}</div>
                    </div>
                  </div>
                </section>
            """;
        var root = baseUrl.TrimEnd('/');
        var desc = "How idle CPU mining works with XMRig and Monero (RandomX): honest daily earnings, electricity break-even, large pages, and US MoneroOcean payouts.";
        return Layout("CPU mining with XMRig & Monero: honest earnings and setup | Otium", desc, body, legalLinks, "/download",
            baseUrl, "/mining/cpu",
            head: JsonLd(
                Breadcrumbs(root, ("Otium", "/"), ("GPU mining", "/mining"), ("CPU mining", "/mining/cpu")),
                Article(root, "CPU mining with XMRig & Monero: honest earnings and setup", desc, "/mining/cpu", "2026-12-20", "2026-12-20"),
                FaqPage(questions)),
            image: MiningPreviewImage(null));
    }

    /// <summary>AMD Radeon GPU mining guide (/mining/amd): Pearl, Quantus and automatic failover.</summary>
    public static string AmdMining(FeePolicy fees, IEnumerable<string> legalLinks, string baseUrl)
    {
        var fee = Percent(fees.FeePercent);
        (string Question, string AnswerHtml)[] questions =
        [
            ("Can AMD Radeon cards mine Pearl with Otium?", "Yes, recent AMD cards (such as the RX 9070 XT and RX 7900 XTX) can run Pearl in SRBMiner-Multi. Otium tests your card automatically and moves to another coin if the pool rejects shares or another coin pays better after electricity."),
            ("Why do NVIDIA cards usually earn more on Pearl?", "Pearl's mining is 8-bit matrix multiplication, which NVIDIA tensor cores accelerate heavily. AMD cards can still mine profitably depending on the model and electricity price, and Otium measures your own card first."),
            ("What about older AMD cards like the RX 580 or RX 6600?", "Older or smaller-memory AMD cards may not qualify for Pearl or may earn less than their power costs at normal household rates. Otium automatically tries eligible coins such as Quantus or free-power-only algorithms and pauses when electricity costs more than mining earns."),
            ("How am I paid with an AMD card?", "The same way as NVIDIA: straight to your own wallet address in USDT, BTC, LTC, BNB, SOL, TRX, ETH or XMR through unMineable (or MoneroOcean in the US)."),
        ];
        var body = $"""
                <section class="page stacked">
                  <div class="wrap">
                    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Otium</a><span aria-hidden="true">/</span><a href="/mining">GPU mining</a><span aria-hidden="true">/</span><span aria-current="page">AMD Radeon cards</span></nav>
                    <div class="panel">
                      <span class="label">AMD Radeon</span>
                      <h1 class="mt-14">Mining with AMD Radeon graphics cards</h1>
                      <p class="lead">Otium supports AMD Radeon cards through SRBMiner-Multi. It tests your card on Pearl and eligible alternatives, picks whichever pays most after electricity, and switches automatically if a pool stops crediting a coin.</p>
                      <div class="actions"><a class="button" href="/download"><span data-download-label>Download Otium</span></a><a class="button ghost" href="/mining">Compare NVIDIA cards</a></div>
                    </div>
                    <div class="panel">
                      <h2>What AMD cards run in Otium</h2>
                      <ul>
                        <li><strong>Recent RDNA cards (RX 7900 XTX, RX 9070 XT, RX 7800 XT):</strong> tested on Pearl first through SRBMiner-Multi. Because Pearl favors NVIDIA tensor cores, actual earnings vary more across AMD generations.</li>
                        <li><strong>Mid-range and older cards (RX 6700 XT, RX 6600, RX 580):</strong> checked against memory limits and electricity break-even. When Pearl isn't supported or doesn't pay after power, Otium falls back to Quantus or pauses cleanly.</li>
                        <li><strong>Automatic share-rejection failover:</strong> if a pool rejects most of your card's shares on an algorithm, Otium sets that algorithm aside and moves to the next paying option automatically.</li>
                        <li><strong>Paid in one wallet:</strong> earnings go straight to your own address alongside CPU mining and optional bandwidth sharing.</li>
                      </ul>
                      <p class="muted">Otium takes {fee} of mining time. Always run the two-minute test in the app for your card's real numbers.</p>
                    </div>
                    <div class="panel">
                      <h2>Questions</h2>
                      <div class="faq">{string.Concat(questions.Select(q => $"<details><summary>{E(q.Question)}</summary><p>{q.AnswerHtml}</p></details>"))}</div>
                    </div>
                  </div>
                </section>
            """;
        var root = baseUrl.TrimEnd('/');
        var desc = "How AMD Radeon GPUs (RX 9070 XT, 7900 XTX, 6700 XT, 6600, RX 580) mine with Otium: Pearl and Quantus support, automatic failover, and honest expectations.";
        return Layout("AMD Radeon mining with Otium: Pearl, Quantus and failover | Otium", desc, body, legalLinks, "/download",
            baseUrl, "/mining/amd",
            head: JsonLd(
                Breadcrumbs(root, ("Otium", "/"), ("GPU mining", "/mining"), ("AMD Radeon cards", "/mining/amd")),
                Article(root, "AMD Radeon mining with Otium: Pearl, Quantus and failover", desc, "/mining/amd", "2026-12-20", "2026-12-20"),
                FaqPage(questions)),
            image: MiningPreviewImage(null));
    }

    /// <summary>schema.org Article block for editorial guides.</summary>
    private static JsonObject Article(string root, string headline, string description, string path, string datePublished, string dateModified) => new()
    {
        ["@type"] = "Article",
        ["headline"] = headline,
        ["description"] = description,
        ["url"] = root + path,
        ["mainEntityOfPage"] = root + path,
        ["datePublished"] = datePublished,
        ["dateModified"] = dateModified,
        ["author"] = new JsonObject { ["@id"] = $"{root}/#organization" },
        ["publisher"] = new JsonObject { ["@id"] = $"{root}/#organization" },
    };

    /// <summary>schema.org data for a page's head. JSON's default escaping turns &lt; into <, so nothing in it can end the script.</summary>
    private static string JsonLd(params JsonNode[] items) =>
        $"""<script type="application/ld+json">{new JsonObject { ["@context"] = "https://schema.org", ["@graph"] = new JsonArray(items) }.ToJsonString()}</script>""";

    private static JsonObject Breadcrumbs(string root, params (string Name, string Path)[] trail) => new()
    {
        ["@type"] = "BreadcrumbList",
        ["itemListElement"] = new JsonArray(trail.Select((t, i) => (JsonNode)new JsonObject
        {
            ["@type"] = "ListItem",
            ["position"] = i + 1,
            ["name"] = t.Name,
            ["item"] = root + t.Path,
        }).ToArray()),
    };

    /// <summary>Questions and answers as search engines read them; answers may hold trusted HTML.</summary>
    private static JsonObject FaqPage(IEnumerable<(string Question, string AnswerHtml)> questions) => new()
    {
        ["@type"] = "FAQPage",
        ["mainEntity"] = new JsonArray(questions.Select(q => (JsonNode)new JsonObject
        {
            ["@type"] = "Question",
            ["name"] = q.Question,
            ["acceptedAnswer"] = new JsonObject { ["@type"] = "Answer", ["text"] = q.AnswerHtml },
        }).ToArray()),
    };
}
