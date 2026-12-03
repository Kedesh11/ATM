namespace AtmLogAgent.Core.Services;

public enum AppendOutcome
{
    /// <summary>Écriture normale à la suite de l'offset acquitté.</summary>
    Written,
    /// <summary>Tout était déjà présent (crash entre l'écriture et l'acquittement) : rien réécrit.</summary>
    AlreadyPresent,
    /// <summary>Écriture partielle précédente complétée sans répéter le début.</summary>
    Resumed,
    /// <summary>Octets non reconnus après l'offset acquitté : tronqués puis réécrits.</summary>
    TruncatedAndRewritten,
    /// <summary>Le fichier distant est plus court que l'offset acquitté (perdu/remplacé côté serveur).</summary>
    RemoteShorter
}

/// <summary>
/// Append idempotent sur un flux distant seekable.
///
/// Principe : l'agent mémorise l'offset distant ACQUITTÉ (<c>committed</c>). Un append SFTP n'est
/// pas atomique et son acquittement local peut être perdu (crash, coupure). À chaque tentative,
/// on compare donc l'état réel du serveur à ce qu'on s'apprête à écrire :
///
///   taille == committed                      → écrire normalement
///   octets après committed == début du lot   → déjà écrit (tout ou partie) : ne pas répéter
///   octets après committed inconnus          → résidu d'écriture corrompue : tronquer à committed
///   taille &lt; committed                      → le serveur a perdu des données : écrire à la fin
///
/// Le résultat est le même quel que soit le nombre de tentatives : ni perte, ni doublon.
/// </summary>
public static class IdempotentAppend
{
    public static (AppendOutcome Outcome, long NewCommitted) Apply(Stream remote, long committed, byte[] payload)
    {
        var size = remote.Length;

        if (size < committed)
        {
            Write(remote, size, payload, 0);
            return (AppendOutcome.RemoteShorter, size + payload.Length);
        }

        var extra = size - committed;
        if (extra > 0)
        {
            var compare = (int)Math.Min(extra, payload.Length);
            var existing = new byte[compare];
            remote.Seek(committed, SeekOrigin.Begin);
            remote.ReadExactly(existing, 0, compare);

            if (existing.AsSpan().SequenceEqual(payload.AsSpan(0, compare)))
            {
                if (extra >= payload.Length)
                    return (AppendOutcome.AlreadyPresent, committed + payload.Length);

                Write(remote, size, payload, (int)extra);   // complète seulement la fin manquante
                return (AppendOutcome.Resumed, committed + payload.Length);
            }

            remote.SetLength(committed);
            Write(remote, committed, payload, 0);
            return (AppendOutcome.TruncatedAndRewritten, committed + payload.Length);
        }

        Write(remote, committed, payload, 0);
        return (AppendOutcome.Written, committed + payload.Length);
    }

    private static void Write(Stream remote, long position, byte[] payload, int from)
    {
        remote.Seek(position, SeekOrigin.Begin);
        remote.Write(payload, from, payload.Length - from);
        remote.Flush();
    }
}
