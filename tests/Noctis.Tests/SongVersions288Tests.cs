using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #288 (follow-up of #263): "-Accapella version-" and "(アカペラver.)" were not read as
/// versions. Every title below is a real release title (iTunes Search, jp/tw storefronts, 12-06)
/// unless it is the reporter's own notation; the artist is the releasing artist.
/// </summary>
public class SongVersions288Tests
{
    private static Track T(string title, string artist) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Artist = artist,
        AlbumArtist = artist,
        Album = "Album",
        FilePath = $"C:/m/{Guid.NewGuid():N}.flac",
        Duration = TimeSpan.FromMinutes(4),
    };

    private static void AssertVersions(string plain, string version, string artist)
    {
        var a = T(plain, artist);
        var b = T(version, artist);
        Assert.True(SongVersions.AreVersions(a, b), $"'{version}' should be a version of '{plain}'");
        Assert.Contains(b, SongVersions.FindOtherVersions(a, new[] { a, b }));
        Assert.Contains(a, SongVersions.FindOtherVersions(b, new[] { a, b }));
    }

    // ── The reporter's two notations ──

    [Theory]
    [InlineData("Lonely Feather", "Lonely Feather -Accapella version-")]   // #288, as written
    [InlineData("Lonely Feather", "Lonely Feather-Accapella version-")]    // no space before the dash
    [InlineData("Lonely Feather", "Lonely Feather-a capella version-")]    // the release's own title
    public void Reporter_DashWrappedAccapellaVersion_IsAVersion(string plain, string version)
        => AssertVersions(plain, version, "シルヴィア・リューネハイム(千菅春香)");

    [Theory]
    [InlineData("のだ", "のだ (アカペラver.)")]      // #288, as written
    [InlineData("のだ", "のだ(アカペラver.)")]
    [InlineData("のだ", "のだ（アカペラver.）")]
    public void Reporter_KatakanaAcapellaGluedVer_IsAVersion(string plain, string version)
        => AssertVersions(plain, version, "成人男性三人組");

    [Theory]
    [InlineData("Lonely Feather -Accapella version-", "Accapella version")]
    [InlineData("Lonely Feather-a capella version-", "a capella version")]
    [InlineData("のだ (アカペラver.)", "アカペラver.")]
    [InlineData("Precious one アカペラver.", "アカペラver.")]
    [InlineData("サイレントマジョリティー off vocal ver.", "off vocal ver.")]
    public void Label_IsTheVersionAsWritten(string title, string expected)
        => Assert.Equal(expected, SongVersions.VersionLabel(title));

    // ── A cappella spellings: one marker, whatever the spelling ──

    [Theory]
    [InlineData("Mann im Mond (A Cappella)")]                        // Die Prinzen
    [InlineData("Alles nur geklaut (A Cappella Version)")]           // Die Prinzen
    [InlineData("I'll Be Home for Christmas (A Capella Version)")]   // Ali Brustofski
    [InlineData("End Of The Road (Acapella Version)")]               // COLOR
    [InlineData("Shape of You (Acapella Version)")]                  // Mike Tompkins
    [InlineData("Where We Started (Acapella Ver.)")]                 // Kenta Dedachi
    [InlineData("甘えちゃってSorry (Acappella)")]                    // AYA a.k.a. PANDA
    [InlineData("光と影の街 (ACAPPELLA)")]                            // 漢 a.k.a. GAMI
    [InlineData("Eye To Eye (Accapella Version)")]                   // LIMELIGHT
    [InlineData("Jesus, Joy Of Man's Desiring (Accapella version)")] // 東方神起
    [InlineData("Dreams Dreams (A-Cappella Ver.)")]                  // SEGA's "A-Cappella Ver." spelling
    [InlineData("UMA (A Cappella ver.)")]                            // Rabbit Cat
    [InlineData("Song (Acapella ver)")]
    [InlineData("Song (Accapella)")]
    [InlineData("のだ (アカペラver.)")]                               // 成人男性三人組
    [InlineData("念には念 (アカペラ Ver.)")]                          // こぶしファクトリー
    [InlineData("僕らの帰り道 -アカペラ Ver-")]                       // ダンツフレーム (CV. 福嶋晴菜) ...
    [InlineData("恋に落ちて〜アカペラVer.〜")]                        // 藤田麻衣子
    [InlineData("本当に伝えたいこと(アカペラ・バージョン)")]          // どぶろっく
    [InlineData("雨の海岸線 (アカペラバージョン)")]                   // もも
    [InlineData("さなだ虫～アカペラバージョン～")]                    // ブリーフ&トランクス
    [InlineData("この曲のせい (大野雄大アカペラver.)")]               // 大野雄大
    [InlineData("島のうた (セイレーンのアカペラver.)")]               // セイレーン(CV.鈴木みのり) ...
    [InlineData("愛がすべて~ア・カペラ Ver.")]                        // スタイリスティックス
    [InlineData("READY TO GO <A cappella ver.>")]                    // PAPA B
    [InlineData("Precious one アカペラver.")]                        // SOLIDEMO
    [InlineData("Savior A Cappella Ver.")]                           // ノグチリョウ
    [InlineData("Song (ｱｶﾍﾟﾗ)")]                                     // half-width katakana
    public void AcapellaSpellings_AllReadAsTheSameMarker(string title)
    {
        var (_, markers) = MatchText.AnalyzeTitle(title);
        Assert.Contains("acapella", markers);
        // No second, spelling-specific marker ("accapella", "capella", "アカペラ") next to it.
        Assert.DoesNotContain(markers, m => m != "acapella" && (m.Contains("cap") || m.Contains("カ")));
    }

    [Theory]
    [InlineData("Song (Acapella Mix)")]
    [InlineData("Song (Accapella Version)")]
    [InlineData("Song (A Cappella)")]
    public void AcapellaSpellings_MatchEachOther_ForTheMatchers(string title)
    {
        // Find Metadata, play-count import, playlist import and phone pairing compare these.
        var reference = MatchText.AnalyzeTitle("Song (Acapella)");
        var (b, markers) = MatchText.AnalyzeTitle(title);
        Assert.Equal(reference.Base, b);
        Assert.Contains("acapella", markers);
    }

    // ── Japanese (and Chinese) version notations ──

    [Theory]
    // instrumental
    [InlineData("これがにほんのおまつりさ", "これがにほんのおまつりさ (インストver.)", "instrumental")]
    [InlineData("ギョロリング♪", "ギョロリング♪ インストver.", "instrumental")]
    [InlineData("もののけ姫", "もののけ姫 ~インストゥルメンタルバージョン~", "instrumental")]
    [InlineData("WANNABE", "WANNABE (Inst.)", "instrumental")]
    [InlineData("初代ゴジラメインテーマ", "初代ゴジラメインテーマ (inst ver.)", "instrumental")]
    [InlineData("ユメヲカケル!", "ユメヲカケル! (Off Vocal)", "instrumental")]
    [InlineData("逃げ水", "逃げ水 〜off vocal ver.〜", "instrumental")]
    [InlineData("流れ弾", "流れ弾 -OFF VOCAL ver.-", "instrumental")]
    [InlineData("サイレントマジョリティー", "サイレントマジョリティー off vocal ver.", "instrumental")]
    [InlineData("最美的期待", "最美的期待 (伴奏)", "instrumental")]
    [InlineData("囂張", "囂張 (伴奏版)", "instrumental")]
    [InlineData("從前說", "從前說 (和聲伴奏版)", "instrumental")]
    // karaoke
    [InlineData("UFO", "UFO(オリジナル・カラオケ)", "karaoke")]
    [InlineData("津軽平野", "津軽平野 (オリジナルカラオケ)", "karaoke")]
    [InlineData("100%無敵", "100%無敵-オリジナルカラオケ-", "karaoke")]
    // remix
    [InlineData("上海ハニー", "上海ハニー(アルバムリミックス)", "remix")]
    [InlineData("高校3年生", "高校3年生 ~リミックス~", "remix")]
    [InlineData("飾りじゃないのよ涙は", "飾りじゃないのよ涙は <ニュー・リミックス・ヴァージョン>", "remix")]
    // live
    [InlineData("アンマー", "アンマー (ライブver.)", "live")]
    [InlineData("オワリはじまり", "オワリはじまり ライブver", "live")]
    [InlineData("時が来た", "時が来た(ライヴ・ヴァージョン)", "live")]
    [InlineData("イレヴン", "イレヴン〔ライヴ・ヴァージョン〕", "live")]
    [InlineData("ドンチャッ", "ドンチャッ～ライヴ・ヴァージョン", "live")]
    // acoustic, 弾き語り (tuki. titles "晩餐歌 (弾き語りver) - Bansanka (Acoustic ver)")
    [InlineData("恋人よ", "恋人よ (アコースティックver.)", "acoustic")]
    [InlineData("ひまわり", "ひまわり〜アコースティックver〜", "acoustic")]
    [InlineData("THE ONE", "THE ONE アコースティックver.", "acoustic")]
    [InlineData("ようこそジャパリパークへ", "ようこそジャパリパークへ(弾き語りver.)", "acoustic")]
    [InlineData("BANDAGE", "BANDAGE-弾き語りver.-", "acoustic")]
    [InlineData("よー、そこの若いの", "よー、そこの若いの -弾き語り ver.-", "acoustic")]
    [InlineData("リョウメンシダ", "リョウメンシダ <弾き語り ver.>", "acoustic")]
    public void JapaneseNotations_AreVersions_WithTheEnglishMarker(string plain, string version, string marker)
    {
        AssertVersions(plain, version, "Artist");
        Assert.Contains(marker, MatchText.AnalyzeTitle(version).Markers);
    }

    [Theory]
    // "Version" words alone: a version, and the plain ones add no marker (like "(Single Version)").
    [InlineData("どんなときも。", "どんなときも。(オリジナル・ヴァージョン)", "")]
    [InlineData("天地ガエシ", "天地ガエシ (シングルバージョン)", "")]
    [InlineData("大迷惑", "大迷惑 (シングル・ヴァージョン)", "")]
    [InlineData("遠く遠く", "遠く遠く ('06 ヴァージョン)", "")]
    [InlineData("明日への手紙", "明日への手紙 (ドラマバージョン)", "ドラマ")]
    [InlineData("勇者王誕生!", "勇者王誕生!―神話(マイソロジー)ヴァージョン―", "神話 マイソロジー")]
    [InlineData("TT", "TT -Japanese ver.-", "japanese")]
    public void JapaneseVersionWords_AreVersions(string plain, string version, string marker)
    {
        AssertVersions(plain, version, "Artist");
        var markers = MatchText.AnalyzeTitle(version).Markers;
        if (marker.Length == 0) Assert.Empty(markers);
        else Assert.Contains(marker, markers);
    }

    // ── False positives: the word in a title that is not a version ──

    [Theory]
    [InlineData("アカペラ", "アカペラストリート")]                 // TRY-TONE
    [InlineData("アカペラ", "アカペラでゆこう")]                   // TRY-TONE
    [InlineData("Acappella", "Gravity Acappella (feat. MOOK)")]   // S.O.U.L
    [InlineData("リミックス", "リミックスタート")]                 // CY8ER
    [InlineData("カラオケ", "カラオケ・サマーバケーション")]       // ハンブレッダーズ
    [InlineData("ロング", "ロング・バージョン")]                   // 稲垣潤一: a song called "Long Version"
    [InlineData("君に、胸キュン。", "君に、胸キュン。-浮気なヴァカンス-")] // YMO
    [InlineData("survival dAnce", "survival dAnce ~no no cry more~")] // TRF
    [InlineData("Song", "Song-Hero-")]
    [InlineData("Song", "Song ~Hero")]
    [InlineData("Song", "Song Hero ver.")]
    public void TitlesThatOnlyContainTheWord_AreNotVersions(string a, string b)
    {
        var x = T(a, "Artist");
        var y = T(b, "Artist");
        Assert.False(SongVersions.AreVersions(x, y));
        Assert.Empty(SongVersions.FindOtherVersions(x, new[] { x, y }));
    }

    [Theory]
    [InlineData("アカペラ")]           // ペンタゴン, ケリス, 若旦那
    [InlineData("インストゥルメンタル")] // ねごと
    [InlineData("カラオケ")]           // ドレイク
    [InlineData("無伴奏")]             // 高橋真梨子
    [InlineData("伴奏")]               // 梁文音
    [InlineData("Inst")]               // fabulousplanes
    [InlineData("Acappella")]          // JB Mpiana & Wenge BCBG
    [InlineData("ロング・バージョン")]  // 稲垣潤一
    [InlineData("-INST.-")]            // ギルガメッシュ: the whole title is the "suffix"
    [InlineData("Forever")]
    public void ASongNamedAfterTheWord_KeepsItsWholeTitle(string title)
    {
        var (b, markers) = MatchText.AnalyzeTitle(title);
        Assert.Equal(MatchText.Fold(title), b);
        Assert.Empty(markers);
    }

    [Fact]
    public void AHeartInTheTitle_IsNotAnAngleBracket()
    {
        // A title in the owner's library: "<" only pairs with ">", never with ")".
        Assert.Equal("demo", SongVersions.VersionLabel("DENIAL </3 (demo)"));
        Assert.Equal("denial3", MatchText.AnalyzeTitle("DENIAL </3 (demo)").Base);
    }

    [Fact]
    public void Unaccompanied_IsNotAnInstrumental()
    {
        // 無伴奏 ("unaccompanied") holds 伴奏 ("accompaniment"): it must not read as an instrumental.
        Assert.DoesNotContain("instrumental", MatchText.AnalyzeTitle("無伴奏チェロ組曲 第1番 (無伴奏)").Markers);
    }

    // ── What the song menu shows ──

    [AvaloniaFact]
    public void Menu_ListsTheVersions_ByYear_WithTheirSuffixAsTheLabel()
    {
        // The owner's dev library holds this EP: its "(Acappella)" track was missing from
        // "Nothin' On You" ▸ Other Versions before #288 (same spelling family as the report).
        Track S(string title, string artist, string album, int year)
        {
            var t = T(title, artist);
            t.Album = album;
            t.Year = year;
            return t;
        }
        var plain = S("Nothin' On You", "B.o.B", "B.o.B Presents: The Adventures of Bobby Ray", 2010);
        var acappella = S("Nothin' On You (Acappella) [feat. Bruno Mars]", "B.o.B, Bruno Mars", "Nothin' On You (feat. Bruno Mars) - EP", 2009);
        var instrumental = S("Nothin' On You (Instrumental)", "B.o.B", "Nothin' On You (feat. Bruno Mars) - EP", 2009);
        var reporterDash = S("Nothin' On You-Accapella version-", "B.o.B", "Singles", 2011);
        var reporterKana = S("Nothin' On You (アカペラver.)", "B.o.B", "Japan Edition", 2012);
        var library = new List<Track> { plain, acappella, instrumental, reporterDash, reporterKana };
        var oldSource = TrackContextMenuBuilder.OtherVersionsSource;
        var oldCommand = TrackContextMenuBuilder.SwitchVersionCommand;
        try
        {
            TrackContextMenuBuilder.OtherVersionsSource = t => SongVersions.FindOtherVersions(t, library);
            TrackContextMenuBuilder.SwitchVersionCommand = new RelayCommand<VersionSwitchRequest>(_ => { });

            var item = new MenuItem();
            TrackContextMenuBuilder.BindOtherVersions(item, plain);
            var headers = item.Items.Cast<MenuItem>().Select(m => (string)m.Header!).ToList();
            Assert.Equal(new[]
            {
                // 2009 twice: the album comes back to tell the rows apart only where they clash.
                "Acappella · 2009",
                "Instrumental · 2009",
                "Accapella version · 2011",
                "アカペラver. · 2012",
            }, headers);
        }
        finally
        {
            TrackContextMenuBuilder.OtherVersionsSource = oldSource;
            TrackContextMenuBuilder.SwitchVersionCommand = oldCommand;
        }
    }

    // ── #263's examples still hold ──

    [Theory]
    [InlineData("Wonderwall", "Wonderwall (Music Box Ver.)")]
    [InlineData("Wonderwall", "Wonderwall -Japanese Ver.-")]
    public void Issue263Examples_StillPass(string plain, string version)
        => AssertVersions(plain, version, "Oasis");

    // ── Album "Other Versions" / edition grouping ──

    [Theory]
    [InlineData("The Album", "The Album (アカペラver.)")]
    [InlineData("The Album", "The Album -Accapella version-")]
    [InlineData("The Album", "The Album (Acappella)")]
    [InlineData("The Album", "The Album (A Cappella)")]
    [InlineData("The Album", "The Album (日本語バージョン)")]
    [InlineData("The Album", "The Album (インストゥルメンタル)")]
    [InlineData("The Album", "The Album（Inst.）")]
    public void AlbumEditions_InJapaneseAndAcapellaSpellings_Collapse(string plain, string edition)
        => Assert.Equal(AlbumTitle.NormalizeForEdition(plain), AlbumTitle.NormalizeForEdition(edition));

    [Theory]
    [InlineData("Greatest Hits (EP1)", "Greatest Hits (EP2)")]
    [InlineData("Sessions (Ver2)", "Sessions (Ver3)")]
    [InlineData("アカペラ", "アカペラストリート")]
    public void AlbumTitles_ThatAreNotEditions_StayApart(string a, string b)
        => Assert.NotEqual(AlbumTitle.NormalizeForEdition(a), AlbumTitle.NormalizeForEdition(b));

    // ── A kana marker inside a longer katakana word is not the marker (lead review 12-06) ──

    [Theory]
    [InlineData("曲名 ～ドライブ～", "live")]                // drive
    [InlineData("曲名 (アライブ)", "live")]                  // alive
    [InlineData("曲名 (クライブ)", "live")]                  // Clive
    [InlineData("曲名 (ライブラリー)", "live")]              // library
    [InlineData("曲名 (ライブラリ ver.)", "live")]
    [InlineData("一番歌 (メガドライブ ver.)", "live")]       // 湘南乃風&中田ヤスタカ: a Mega Drive version
    [InlineData("曲名 (インストール ver.)", "instrumental")] // install
    [InlineData("曲名 (インストアライブ)", "instrumental")]  // an in-store live recording
    [InlineData("曲名 (カラオケボックス)", "karaoke")]
    [InlineData("曲名 (リミックスタート)", "remix")]         // CY8ER's song title
    public void AKanaMarkerInsideALongerWord_IsNotThatMarker(string title, string marker)
        => Assert.DoesNotContain(marker, MatchText.AnalyzeTitle(title).Markers);

    [Theory]
    [InlineData("曲名", "曲名 ～ドライブ～")]
    [InlineData("曲名", "曲名 (アライブ)")]
    [InlineData("曲名", "曲名 (ライブラリー)")]
    [InlineData("曲名", "曲名 (インストール)")]
    [InlineData("曲名", "曲名 (シングルマザー)")]
    [InlineData("曲名", "曲名 (シングルベッド)")]
    [InlineData("曲名", "曲名 (オリジナルラブ)")]     // a band name
    [InlineData("曲名", "曲名 (カラオケボックス)")]
    [InlineData("曲名", "曲名 (バージョンアップ)")]   // "upgrade", not a version
    public void ASubtitleWithAKanaMarkerInsideAWord_IsNotStripped(string plain, string subtitled)
    {
        var x = T(plain, "Artist");
        var y = T(subtitled, "Artist");
        Assert.False(SongVersions.AreVersions(x, y));
        Assert.Empty(SongVersions.VersionLabel(subtitled));
    }

    [Theory]
    [InlineData("曲名 (インストアライブ)", "live")]
    [InlineData("旅をしませんか (スタジオライブ)", "live")]                     // 空気公団
    [InlineData("石狩挽歌 (スタジオライブバージョン)", "live")]                 // 神野美伽
    [InlineData("曲名 (ライブバージョン)", "live")]
    [InlineData("時が来た(ライヴ・ヴァージョン)", "live")]                      // 石丸 幹二
    [InlineData("雨の海岸線 (アカペラバージョン)", "acapella")]                 // もも
    [InlineData("のだ (アカペラver.)", "acapella")]                             // 成人男性三人組
    [InlineData("津軽平野 (オリジナルカラオケ)", "karaoke")]                    // 吉幾三
    [InlineData("上海ハニー(アルバムリミックス)", "remix")]                     // ORANGE RANGE
    [InlineData("ゴミ箱から、ブルース ~ピアノインストver.~", "instrumental")]   // 佐藤洋介
    [InlineData("唇よ、熱く君を語れ オリジナルカバーインストVer.", "instrumental")] // NIYARI計画
    [InlineData("愛してやまない音楽を(アカペラ ver.) (2013.04.05 ライブハウスツアー''FUN!FUN!FUN!''/恵比寿LIQUIDROOM)(Live)", "live")] // andymori
    public void GluedKnownWords_KeepTheirMarker(string title, string marker)
    {
        Assert.Contains(marker, MatchText.AnalyzeTitle(title).Markers);
        AssertVersions(title[..title.IndexOfAny(new[] { ' ', '(', '～', '~' })].TrimEnd('、'), title, "Artist");
    }

    [Theory]
    [InlineData("明日への手紙 (ドラマバージョン)", "ドラマ")]  // 手嶌葵: "Version" ends the word, so any word before it names the version
    [InlineData("一番歌 (メガドライブ ver.)", "メガドライブ")]
    public void AVersionWord_AfterAnUnknownWord_StillMakesAVersion(string title, string marker)
        => Assert.Contains(marker, MatchText.AnalyzeTitle(title).Markers);

    [Theory]
    [InlineData("Album", "Album (インストール)")]
    [InlineData("Album", "Album ～ドライブ～")]
    [InlineData("Album", "Album (ライブラリー)")]
    public void AlbumSubtitles_WithAKanaMarkerInsideAWord_AreNotEditions(string a, string b)
        => Assert.NotEqual(AlbumTitle.NormalizeForEdition(a), AlbumTitle.NormalizeForEdition(b));
}
