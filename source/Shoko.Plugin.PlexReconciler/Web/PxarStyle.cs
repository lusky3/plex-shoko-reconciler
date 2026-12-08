using System.Text.RegularExpressions;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// The look of the admin pages: the colors, radii and shadows of Shoko's own web UI ("Shoko Gray" theme, from
/// Shoko-WebUI's <c>theme-shoko-gray.css</c>), so the pages read as part of it inside the iframe. Shoko's web UI is
/// dark only, so these pages are too, and they do not follow the browser's color scheme. One inline stylesheet and no
/// script, under the existing CSP.
/// </summary>
public static partial class PxarStyle
{
    /// <summary>The page background, which the <c>theme-color</c> meta tag repeats.</summary>
    public const string PageColor = "#282e38";

    /// <summary>Colors and sizes in one place; the rules below use only these.</summary>
    private const string Tokens = """
        :root{color-scheme:dark;
        --page:#282e38;--panel:#2c333e;--panel-alt:#282e38;--border:#21242b;--input:#1e2027;--thead:#22262f;
        --text:#cfd8e3;--muted:#9eabbd;--primary:#44a3ff;--primary-hover:#64b3ff;--on-accent:#010f1c;
        --ok:#10c469;--warn:#f9c851;--bad:#ff6c6c;--bad-hover:#fa7676;--other:#b981ff;
        --nav:#353d4a;--item:#85c3ff1a;--item-hover:#bacfe41a;--item-text:#a9d5ff;
        --secondary:#353d4a;--secondary-border:#282c34;--secondary-hover:#404a59;--selected:#283654;
        --radius:.5rem;--radius-lg:.75rem;--shadow:0 4px 4px #00000040;
        --font:Sora,system-ui,-apple-system,"Segoe UI",Roboto,"Helvetica Neue",sans-serif;
        --mono:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}
        """;

    private const string Rules = """
        *,*::before,*::after{box-sizing:border-box}
        html{background:var(--page);-webkit-text-size-adjust:100%;scroll-padding-top:5rem}
        @media (pointer:fine){html{overscroll-behavior:none}}
        body{margin:0;font:400 .9375rem/1.6 var(--font);color:var(--text);background:var(--page);-webkit-tap-highlight-color:transparent}
        a{color:var(--primary);text-underline-offset:.2em}
        a:hover{color:var(--primary-hover)}
        h1,h2,h3{text-wrap:balance;font-weight:600;line-height:1.3}
        h1{font-size:1.6rem;margin:.25rem 0 1rem}
        h3{font-size:1rem;margin:1.5rem 0 .5rem}
        p{margin:.6rem 0;text-wrap:pretty}
        small{color:var(--muted);font-size:.78em}
        code,pre{font-family:var(--mono)}
        code{background:var(--input);border:1px solid var(--border);border-radius:.3rem;padding:.1rem .4rem;font-size:.85em;overflow-wrap:anywhere}
        pre{margin:0;white-space:pre-wrap;max-width:28rem;font-size:.8rem}
        :focus-visible{outline:2px solid var(--primary);outline-offset:2px;border-radius:.25rem}

        .skip{position:absolute;left:.75rem;top:-4rem;z-index:10;padding:.5rem 1rem;border-radius:var(--radius);background:var(--primary);color:var(--on-accent);font-weight:500;text-decoration:none}
        .skip:focus-visible{top:.75rem}

        .topnav{position:sticky;top:0;z-index:5;background:var(--nav);border-bottom:1px solid var(--border);box-shadow:var(--shadow)}
        .bar{max-width:80rem;margin:0 auto;padding:.5rem 1rem;display:flex;flex-wrap:wrap;align-items:center;gap:.25rem 1.5rem}
        .brand{font-weight:600;color:var(--text);letter-spacing:.01em}
        .topnav nav{display:flex;flex-wrap:wrap;gap:.25rem}
        .topnav nav a{padding:.4rem .85rem;border-radius:var(--radius);color:var(--item-text);text-decoration:none;font-weight:500;transition:background-color .15s,color .15s}
        .topnav nav a:hover{background:var(--item-hover);color:var(--text)}
        .topnav nav a[aria-current]{background:var(--item);color:var(--primary)}

        main{max-width:80rem;margin:0 auto;padding:1.5rem 1rem 3rem;padding-left:max(1rem,env(safe-area-inset-left));padding-right:max(1rem,env(safe-area-inset-right))}

        .panel{background:var(--panel);border:1px solid var(--border);border-radius:var(--radius-lg);margin:0 0 1.25rem;box-shadow:var(--shadow)}
        .panel>h2{margin:0;padding:.85rem 1.25rem;font-size:1.05rem;background:var(--panel-alt);border-bottom:1px solid var(--border);border-radius:var(--radius-lg) var(--radius-lg) 0 0}
        .panel-body{padding:1rem 1.25rem 1.25rem}
        .panel-body>:first-child{margin-top:0}
        .panel-body>:last-child{margin-bottom:0}

        .card{max-width:44rem;background:var(--panel);border:1px solid var(--border);border-radius:var(--radius-lg);box-shadow:var(--shadow);padding:1.25rem 1.5rem}
        .card>h1{margin-top:0;font-size:1.3rem}

        .stats{display:grid;grid-template-columns:repeat(auto-fit,minmax(13rem,1fr));gap:1rem;margin:0 0 1.25rem}
        .stat{background:var(--panel);border:1px solid var(--border);border-radius:var(--radius-lg);box-shadow:var(--shadow);padding:1rem 1.25rem;min-width:0}
        .stat-label{margin:0;font-size:.78rem;color:var(--muted);letter-spacing:.04em;text-transform:uppercase}
        .stat-value{margin:.2rem 0 0;font-size:1.2rem;font-weight:600;overflow-wrap:anywhere}
        .stat-note{margin:.1rem 0 0;font-size:.82rem;color:var(--muted)}

        table{width:100%;border-collapse:separate;border-spacing:0;font-size:.85rem;font-variant-numeric:tabular-nums}
        th,td{padding:.55rem .8rem;text-align:left;vertical-align:top;border-bottom:1px solid var(--border)}
        thead th{background:var(--thead);color:var(--muted);font-weight:500;font-size:.78rem;letter-spacing:.03em;white-space:nowrap}
        tbody tr:last-child>*{border-bottom:0}
        tbody tr:hover>td{background:var(--item-hover)}
        .scroll{overflow-x:auto;max-width:100%;margin:.75rem 0;background:var(--panel);border:1px solid var(--border);border-radius:var(--radius-lg);box-shadow:var(--shadow);overscroll-behavior-x:contain}
        .scroll table{margin:0}
        .kv{font-size:.9rem}
        .kv th{width:13rem;font-weight:400;color:var(--muted);white-space:normal}
        .kv td{overflow-wrap:anywhere}
        .kv tr:hover>td{background:transparent}
        .path{font-size:.8em;color:var(--muted);overflow-wrap:anywhere}
        td:has(>.path){min-width:16rem}
        time,td>a{white-space:nowrap}

        .note{color:var(--muted)}
        .ok,.bad,.warn{font-weight:500}
        .ok{color:var(--ok)}.bad{color:var(--bad)}.warn{color:var(--warn)}
        span.ok,span.bad,span.warn{display:inline-block;padding:0 .6rem;border-radius:999px;font-size:.82rem;line-height:1.55;border:1px solid color-mix(in srgb,currentColor 45%,transparent);background:color-mix(in srgb,currentColor 12%,transparent)}
        .notice,.problem{border:1px solid;border-radius:var(--radius);padding:.7rem 1rem;margin:.9rem 0}
        .notice{border-color:#44a3ff66;background:#44a3ff14}
        .problem{border-color:#ff6c6c66;background:#ff6c6c14}
        .problem ul{margin:.3rem 0 0;padding-left:1.2rem}

        .actions{display:flex;flex-wrap:wrap;align-items:center;gap:.5rem;margin:1rem 0 .25rem}
        .actions form{margin:0}
        .actions a,button{display:inline-flex;align-items:center;justify-content:center;min-height:2.25rem;padding:.35rem 1rem;border-radius:var(--radius);border:1px solid var(--secondary-border);background:var(--secondary);color:var(--text);font:inherit;font-weight:500;text-decoration:none;cursor:pointer;touch-action:manipulation;transition:background-color .15s,border-color .15s}
        .actions a:hover,button:hover{background:var(--secondary-hover);color:var(--text)}
        button.primary{background:var(--primary);border-color:var(--border);color:var(--on-accent)}
        button.primary:hover{background:var(--primary-hover);color:var(--on-accent)}
        button.danger{background:var(--bad);border-color:var(--border);color:var(--on-accent)}
        button.danger:hover{background:var(--bad-hover);color:var(--on-accent)}

        form{display:inline-block;margin:.25rem 0}
        .panel form{display:block}
        td>input{width:100%;box-sizing:border-box}
        form[method=get]{display:flex;flex-wrap:wrap;align-items:flex-end;gap:.75rem 1rem;margin:.9rem 0}
        label{display:inline-flex;flex-direction:column;gap:.25rem;font-size:.8rem;color:var(--muted)}
        label:has(>input[type=checkbox]){flex-direction:row;align-items:center;gap:.6rem;font-size:.95rem;color:var(--text);padding:.35rem 0;min-height:2.25rem}
        select,input:not([type=checkbox],[type=hidden]){min-height:2.25rem;padding:.35rem .65rem;border:1px solid var(--border);border-radius:.375rem;background-color:var(--input);color:var(--text);font:inherit}
        select option{background-color:var(--input);color:var(--text)}
        input[type=checkbox]{width:1.1rem;height:1.1rem;accent-color:var(--primary)}
        fieldset{margin:.5rem 0 1rem;padding:.5rem 1rem .75rem;border:1px solid var(--border);border-radius:var(--radius);background:var(--panel-alt)}
        legend{padding:0 .4rem;color:var(--muted);font-size:.85rem}
        ol{padding-left:1.4rem}
        li{margin:.4rem 0}

        details{margin:.9rem 0;padding:.4rem 1rem;border:1px solid var(--border);border-radius:var(--radius);background:var(--panel-alt)}
        summary{cursor:pointer;padding:.25rem 0;font-weight:500;color:var(--item-text)}
        dt{margin-top:.7rem;font-weight:500}
        dd{margin:.15rem 0 0 1rem;color:var(--muted)}
        footer{margin-top:2rem;font-size:.82rem}

        @media (pointer:coarse){.actions a,button,select,input:not([type=checkbox],[type=hidden]){min-height:2.75rem}}
        @media (max-width:40rem){
        main{padding-top:1rem}
        .kv,.kv tbody,.kv tr,.kv th,.kv td{display:block;width:auto}
        .kv th{padding-bottom:0;border-bottom:0}
        .stats{grid-template-columns:1fr 1fr}}
        @media (prefers-reduced-motion:reduce){*,*::before,*::after{transition:none!important;scroll-behavior:auto!important}}
        """;

    /// <summary>The whole stylesheet, with the layout whitespace of the source above squeezed out.</summary>
    public static readonly string Css = Squeeze(Tokens + "\n" + Rules);

    /// <summary>
    /// Just enough for the sign-in page, which loads before any admin page: the same background and text, so the iframe
    /// does not flash white, and one centered message.
    /// </summary>
    public static readonly string SignIn = Squeeze(Tokens + """
        html{background:var(--page)}
        body{margin:0;min-height:100vh;display:grid;place-items:center;padding:1rem;font:400 .9375rem/1.6 var(--font);color:var(--text);background:var(--page)}
        p{margin:0;max-width:34rem;text-align:center;text-wrap:balance}
        """);

    private static string Squeeze(string css) => WhiteSpace().Replace(css, " ").Replace("{ ", "{").Replace("; ", ";").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
