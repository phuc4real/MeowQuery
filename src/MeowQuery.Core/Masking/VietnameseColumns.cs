using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MeowQuery.Core.Configuration;

namespace MeowQuery.Core.Masking;

/// <summary>The <c>pii-vi</c> preset (FR-10.2): Vietnamese names of columns that identify a person. A name is read as words without
/// their marks, so <c>HoTenKhachHang</c>, <c>ho_ten_khach_hang</c> and <c>Họ tên khách hàng</c> are the same.</summary>
internal static partial class VietnameseColumns
{
    /// <summary>The first match counts. A term is whole words anywhere in the name; '^' and '$' tie it to the start and the end.
    /// '~' also takes it as the beginning of a name whose words can't be told apart.</summary>
    private static readonly (string[] Terms, MaskingStrategy Strategy, int First, int Last)[] Known = Read(
        (["thu dien tu", "^email$", "email khach hang", "email kh", "email nhan vien", "email nv", "email lien he", "email ca nhan", "email nguoi nhan"], MaskingStrategy.Email, 0, 0),
        (["ngay sinh~", "nam sinh~", "sinh nhat~", "ngay thang nam sinh"], MaskingStrategy.RedactType, 0, 0),
        (["dien thoai~", "sdt~", "so dt", "so di dong", "^di dong$", "dtdd"], MaskingStrategy.Partial, 0, 4),
        (["cccd~", "cmnd~", "cmtnd~", "so cmt", "can cuoc~", "chung minh nhan dan~", "chung minh thu", "so dinh danh", "dinh danh ca nhan", "ho chieu~", "gplx",
            "giay phep lai xe", "bang lai xe", "ma so thue~", "mst", "^bhxh$", "so bhxh", "ma bhxh", "so bao hiem xa hoi", "^bhyt$", "so bhyt", "ma bhyt", "the bhyt",
            "so bao hiem y te", "the bao hiem y te", "bien so xe", "bien kiem soat"], MaskingStrategy.Full, 0, 0),
        (["so the$", "so the tin dung", "so the ngan hang", "so the atm", "so tai khoan~", "so tk", "stk"], MaskingStrategy.Partial, 0, 4),
        (["dia chi~", "noi o", "cho o", "thuong tru", "noi tam tru", "noi cu tru", "que quan", "nguyen quan", "ho khau", "hktt", "noi sinh"], MaskingStrategy.Full, 0, 0),
        (["ho ten~", "ho va ten~", "ho dem", "ho lot", "ten dem", "ten lot", "ten khach hang~", "ten kh", "ten nhan vien~", "ten nv", "ten benh nhan", "ten hoc sinh",
            "ten sinh vien", "ten giao vien", "ten tai xe", "ten lai xe", "ten chu xe", "ten chu ho", "ten chu the", "ten chu tai khoan", "ten chu so huu",
            "ten nguoi dung", "ten nguoi nhan", "ten nguoi gui", "ten nguoi mua", "ten nguoi ban", "ten nguoi lien he", "ten nguoi dai dien", "ten nguoi than",
            "ten nguoi phu trach", "nguoi lien he", "nguoi dai dien", "ten cha$", "ten me$", "ten vo$", "ten chong$"], MaskingStrategy.Partial, 1, 0));

    // About such a value rather than the value itself: LoaiCCCD, DaXacThucSDT, DiaChiId, NgayCap of a card.
    private static readonly HashSet<string> AboutFirst = ["loai", "is", "has", "da", "la", "co"];
    private static readonly string[] AboutLast = [" id", " type", " status", " count", " trang thai", " ngay cap", " noi cap", " hop le"];

    public static (MaskingStrategy Strategy, int First, int Last)? Find(string name)
    {
        var words = Words(name);
        if (words.Length == 0 || AboutFirst.Contains(words[0])) return null;
        var spaced = string.Join(' ', words);
        if (AboutLast.Any(a => spaced.EndsWith(a, StringComparison.Ordinal))) return null;

        // Compared without the spaces, since not every name shows its words (hoten), but only from the start of one to the end of one.
        var joined = string.Concat(words);
        var edges = new HashSet<int> { 0 };
        var at = 0;
        foreach (var word in words) edges.Add(at += word.Length);
        // PostgreSQL makes sodienthoaikhachhang of SoDienThoaiKhachHang. Such a name is also taken without 'so', number.
        var run = words.Length == 1 && !AboutLast.Any(a => joined.EndsWith(a[1..].Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal));
        if (run && joined.StartsWith("so", StringComparison.Ordinal)) edges.Add(2);
        foreach (var (terms, strategy, first, last) in Known)
            if (terms.Any(Matches)) return (strategy, first, last);
        return null;

        bool Matches(string term)
        {
            var fromStart = term[0] == '^';
            var toEnd = term[^1] == '$';
            var begins = run && term[^1] == '~';
            var text = term.AsSpan(fromStart ? 1 : 0).TrimEnd("$~");
            for (var i = 0; i + text.Length <= joined.Length; i++)
            {
                if (fromStart && i > 0) return false;
                if (edges.Contains(i) && (begins || edges.Contains(i + text.Length)) && (!toEnd || i + text.Length == joined.Length)
                    && joined.AsSpan(i, text.Length).SequenceEqual(text)) return true;
            }
            return false;
        }
    }

    private static string[] Words(string name)
    {
        var plain = new StringBuilder(name.Length);
        foreach (var c in name.IsNormalized(NormalizationForm.FormD) ? name : Decompose(name))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) plain.Append(c switch { 'đ' => 'd', 'Đ' => 'D', _ => c });
        return WordEdge().Replace(plain.ToString(), " ").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string Decompose(string name)
    {
        try { return name.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException) { return name; } // Half a surrogate pair.
    }

    private static (string[], MaskingStrategy, int, int)[] Read(params (string[] Terms, MaskingStrategy Strategy, int First, int Last)[] known) =>
        [.. known.Select(k => (k.Terms.Select(t => t.Replace(" ", "", StringComparison.Ordinal)).ToArray(), k.Strategy, k.First, k.Last))];

    /// <summary>hoTen, SDTKhach, sdt2, and everything that is neither a letter nor a digit.</summary>
    [GeneratedRegex(@"[^a-zA-Z0-9]+|(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[a-zA-Z])(?=[0-9])")]
    private static partial Regex WordEdge();
}
