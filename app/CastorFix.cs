using System.Security.Cryptography;

namespace SenpaiCast;

// O Castor mede a velocidade da TV e, se acha que ela está lenta, troca o codificador e a
// resolução no meio do vídeo (regra "choked", em health/rules.go). Cada troca deixa a tela
// preta por 1 segundo, e ele não tem opção para desligar isso: aqui a regra passa a responder "não".
// ponytail: preso ao castor.exe 2.6.1 (package.json); ao trocar a versão, refazer Sha e At, ou remover se surgir a opção.
static class CastorFix
{
    const string Sha = "B3B04ADDBEF1EC623E4CCE782B60F723EBDC3394053005576C7342796ABA5DB7";
    const int At = 0xD6CDC0; // health.init.func8
    static readonly byte[] No = [0x31, 0xC0, 0xC3]; // return false

    // Devolve true se o arquivo está corrigido. Qualquer outro arquivo fica como está.
    public static bool Apply(string exe)
    {
        using (var f = File.OpenRead(exe))
        {
            var now = new byte[No.Length];
            if (f.Length < At + No.Length) return false;
            f.Position = At;
            f.ReadExactly(now);
            if (now.AsSpan().SequenceEqual(No)) return true;
        }
        var data = File.ReadAllBytes(exe);
        if (Convert.ToHexString(SHA256.HashData(data)) != Sha) return false;
        No.CopyTo(data, At);
        // Grava ao lado e troca: fechar no meio não estraga o Castor.
        File.WriteAllBytes(exe + ".novo", data);
        File.Move(exe + ".novo", exe, true);
        return true;
    }
}
