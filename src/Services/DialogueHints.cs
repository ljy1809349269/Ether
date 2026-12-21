using Microsoft.Data.Sqlite;

using System.Text.RegularExpressions;



namespace Ether.Services;



internal static class DialogueHints

{

    // Normalize emphatic katakana only for model input, never the OCR display.
    private static readonly Regex Emphasis=new(@"(?<![ァ-ヺー])[ァ-ヺ]{3,9}(?=し[てたまな]|する|な[ぁ-ゖ一-鿿]|を|に|は|が|で|だ|と|の)");
    internal static string NormalizeEmphasis(string source)
    {
        if(!Emphasis.IsMatch(source))return source;
        try
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
                DataSource=AppPaths.SqliteDictPath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=1}.ToString());
            db.Open();
            using var query=db.CreateCommand();
            query.CommandText="SELECT headword,priority FROM jp_entries WHERE reading=$word ORDER BY priority DESC LIMIT 2";
            var reading=query.Parameters.Add("$word",SqliteType.Text);
            return Emphasis.Replace(source,m=>{
                var kana=string.Concat(m.Value.Select(c=>(char)(c-96)));
                if(kana=="ところ" && m.Index>0 && "うくすつぬむるぐぶ".Contains(source[m.Index-1]))return kana;
                reading.Value=kana;
                using var rows=query.ExecuteReader();
                if(!rows.Read())return m.Value;
                string word=rows.GetString(0);
                int priority=rows.GetInt32(1);
                if(priority<100 || !word.Any(c=>c is >= '一' and <= '鿿') ||
                   rows.Read() && rows.GetInt32(1)>=priority && rows.GetString(0)!=word)return m.Value;
                return word;
            },8);
        }
        catch(SqliteException){return source;}
    }

    // Only look up kana written for emphasis. Keep names and the visible source intact.

    internal static string Katakana(string source)

    {

        var words=Regex.Matches(source,@"(?<![ァ-ヺー])[ァ-ヺ]{2,9}(?![ァ-ヺー]|くん|さん|様|ちゃん)")

            .Select(m=>m.Value).Distinct().Take(5).ToArray();

        if(words.Length==0)return "";

        try

        {

            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{

                DataSource=AppPaths.SqliteDictPath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=1}.ToString());

            db.Open();

            using var query=db.CreateCommand();

            query.CommandText="SELECT headword,meaning_zh FROM jp_entries WHERE reading=$word ORDER BY priority DESC LIMIT 2";

            var reading=query.Parameters.Add("$word",SqliteType.Text);

            List<string> hints=[];

            bool aspect=Regex.IsMatch(source,@"[うくすつぬむるぐぶ]トコロ(?:だ|で|に|を)");

            if(aspect)hints.Add("动词原形＋ところだ表示正要做某事，过去式表示当时正要做某事");

            foreach(var word in words)

            {

                if(aspect && word=="トコロ")continue;

                reading.Value=string.Concat(word.Select(c=>(char)(c-96)));

                using var rows=query.ExecuteReader();

                if(!rows.Read())continue;

                var head=rows.GetString(0);

                if(head.Any(c=>c is >= 'ァ' and <= 'ヺ'))continue;

                var meaning=Regex.Replace(rows.GetString(1),@"^[A-Za-z., ]+","").Split("Note")[0];

                if(meaning.Length==0)continue;

                hints.Add($"{word}（{head}）：{meaning[..Math.Min(meaning.Length,18)]}");

            }

            return hints.Count==0?"":"以下是可选词义，仅在符合上下文时采用，不输出注释。"+string.Join("；",hints);

        }

        catch(SqliteException){return "";}

    }

}
