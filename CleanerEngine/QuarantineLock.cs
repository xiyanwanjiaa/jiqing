using System.Security.Cryptography;

namespace CleanerEngine;

/// <summary>
/// 隔离区密码锁（v0.3.16.0，用户定版形态）：可选、默认关；只锁三个动作
/// ——隔离区的「彻底删除」「恢复」、修改隔离区设置（位置/保留天数/上限）。
/// 密码只存 PBKDF2(SHA-256) 哈希＋随机盐，绝不存明文；校验全在本地、
/// 不联网。输错不做惩罚性锁定（小白友好），由宿主给明确错误提示；
/// 解锁不落任何持久状态——每个动作各自带密码校验（宿主口径），天然
/// 只活在「当前这一次操作」里。
///
/// 丑话（设置界面同文呈现）：此锁防的是家人手贱点错，不是加密——隔离区
/// 文件本体仍在硬盘上，懂的人绕过软件仍可动；忘记密码则恢复/彻底删除
/// 锁死，只能等隔离文件到期自动清理（到期自动清理与容量回收不经本锁、
/// 照常工作——那两条路是宿主内部逻辑，永不调用 Decide）。
/// </summary>
public static class QuarantineLock
{
    public const int Iterations = 100_000;
    public const int SaltBytes = 16;
    public const int HashBytes = 32;

    /// <summary>锁闸判定：NotSet＝没设密码（无拦截）／Granted＝密码对
    /// （放行）／Required＝设了密码但没给（拦截）／Denied＝给了但不对
    /// （拦截）。三个受锁动作与设置变更共用这一份判定，不许两处漂移。</summary>
    public enum Gate { NotSet, Granted, Required, Denied }

    public static bool IsSet(string? saltB64, string? hashB64)
        => !string.IsNullOrWhiteSpace(saltB64) && !string.IsNullOrWhiteSpace(hashB64);

    /// <summary>为新密码生成（盐, 哈希）对，均为 Base64。空密码拒绝。</summary>
    public static (string SaltB64, string HashB64) CreateHash(string password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("密码不能为空", nameof(password));
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return (Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    /// <summary>校验密码：存储值损坏/解码失败一律 false（宁可锁死走
    /// 到期清理，也不许坏数据放行）。定长比较防时序侧信道。</summary>
    public static bool Verify(string? password, string? saltB64, string? hashB64)
    {
        if (string.IsNullOrEmpty(password) || !IsSet(saltB64, hashB64)) return false;
        try
        {
            var salt = Convert.FromBase64String(saltB64!);
            var expect = Convert.FromBase64String(hashB64!);
            if (expect.Length == 0) return false;
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, expect.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expect);
        }
        catch { return false; }
    }

    public static Gate Decide(string? saltB64, string? hashB64, string? providedPassword)
    {
        if (!IsSet(saltB64, hashB64)) return Gate.NotSet;
        if (string.IsNullOrEmpty(providedPassword)) return Gate.Required;
        return Verify(providedPassword, saltB64, hashB64) ? Gate.Granted : Gate.Denied;
    }
}
