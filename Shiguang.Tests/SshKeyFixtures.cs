namespace Shiguang.Tests;

/// <summary>
/// Real private keys generated with ssh-keygen purely as test
/// fixtures for the B4 private-key work (parser classification,
/// service wiring). They guard nothing, were never deployed,
/// and exist so the tests exercise SSH.NET's actual behavior
/// against actual key material instead of hand-drawn strings.
/// The encrypted fixtures' passphrase is "right-pass".
/// </summary>
internal static class SshKeyFixtures
{
    public const string RightPassphrase = "right-pass";
    public const string WrongPassphrase = "wrong-pass";

    /// <summary>OpenSSH-format RSA (1024-bit), unencrypted.</summary>
    public const string RsaOpenSshPlain = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAlwAAAAdzc2gtcn
NhAAAAAwEAAQAAAIEA4LgHX5I6SSO0B5arakBof8OKXWpUyR9Gi84bMKiZi1+LCKIPWn4E
baxvq4986Mi3iKNe3wu8VtrQrflbN/iIgd+IVXDBi9sk7Lfow5abuwhU/foMH20mhzu/Hm
QmqyAzp0vqxAlN721tLQwNkqpebhyEcofyG4MCHtQJHPfnlvUAAAII6QBqX+kAal8AAAAH
c3NoLXJzYQAAAIEA4LgHX5I6SSO0B5arakBof8OKXWpUyR9Gi84bMKiZi1+LCKIPWn4Eba
xvq4986Mi3iKNe3wu8VtrQrflbN/iIgd+IVXDBi9sk7Lfow5abuwhU/foMH20mhzu/HmQm
qyAzp0vqxAlN721tLQwNkqpebhyEcofyG4MCHtQJHPfnlvUAAAADAQABAAAAgBs3DmWLrx
VmhooYvD/M9xrqEprHoucMq52I45AcCyRu+Mad4eAivOSPaqLLaOREUr3wky/OGwwlyfoX
5e08Y0OlNp6RfoT8kpXJCIgQw3bTMiCODi+WVXmL9cFXNlas+LNau0fViwmlYiDUHaDkte
ah4tphRQiVLu77lns8mXGBAAAAQQCndFtI2RXNlSB7f9JnkN//BLokoSRbODIQDiTqgzog
p6E//DywQnXxKKWJYhNajvHgSyJoOZJ25bjG71rodoL2AAAAQQDx6IBlSZoUd4qz647HLa
n+AeYPh+pwBgppPbc2IwJ2ssjdWg0W0mZdmXUCLtBNXa0WjQmHF6J/o6djQhnctDiVAAAA
QQDtzzAon5GwPgfQPlLtDeX+AU4pUsXr5rl6YLhU9IkLD0KAiuQDADCj2RD0eJQJHe7McS
DQns68v5P38F4PV2zhAAAAEXJvb3RAaHRjaC1ydW50aW1lAQ==
-----END OPENSSH PRIVATE KEY-----
""";

    /// <summary>OpenSSH-format RSA (1024-bit), encrypted; passphrase is "right-pass".</summary>
    public const string RsaOpenSshEncrypted = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHIAAAAGYmNyeXB0AAAAGAAAABBwHMWm+M
/rEvisTyVfA4RRAAAAGAAAAAEAAACXAAAAB3NzaC1yc2EAAAADAQABAAAAgQD0g2RZECy+
VDe8asJVbBCsMD+cDvBW3ppoVX3UYiZyNj4GVN5peqc2PzQokLICpY7ZF70d3rmUViC8mt
cYLUnPynUodVroJnuT/R61KPvqyJomQwrx4r8Ii+PRevAxd3UYYwjKXdHEAt3nR/UHWkty
9+xmnTeTEe7xNuYEIxHKYQAAAhCfwVPjOUlmq3unnNhmIS8IzairT3EIAcGvUqIWiGZgTh
uycSFkBoD7nRYolhVfB1MEr7xX5afEC/5mXxD5hbSOzlvfn6NVUrRZTkQgKClZKHkwSR9G
0m6pBNKfFwt+yGvRrVd2acc9pcAwZWwTVgOU31DOccRDFGvY66HzN4PlfMDhPd2BJBgHlO
5NKufrHSvXE3rDSpxmgUkIQaj3+6v8adryHd/l9fqeho+HX800Y5br6xoI5Zcd0LDrpUvw
f3kviiykdRk+85FPnG4roAKZu/AGKZXKAEoK39rjKtkWAL1lsg8ZJNV2keI2P1SoCtkgM+
P96diXbcnHDGCT2PupUEVDh1TS8J2WqE+4yrY4RA6lCodtIU53w6jisLnXuxOV8daihM4H
xuZE5fgdXBO8o100JVP/25Yy6j3kzFaZS3uZ7RcP3taA1iYCH9bJ5tHYT9uF3PfpMAWMBm
KWr8/aGrBdqDk2uwBpmP37XIoVNNBBUYquZn2FLfzXJUOeGki/KCKdhmh2m2GcNhmVh+9E
6uh07my9CjAbdBdl4ruYor7pJuxhMWztaLqeLtTg1c3IykL1Aj9eJIQnc20j/cH/4s6jPN
WRBMQ0j8FowuaSzjCQe0aQvhV8YFLGN0Zl4YMGoZkfKdJJfkYPl0Zzu9uBQvKx1mbCCaBI
+LvihUx+hBDySXQ8vplB/M+gSsL9sdM=
-----END OPENSSH PRIVATE KEY-----
""";

    /// <summary>Traditional PEM RSA (1024-bit), encrypted; passphrase is "right-pass".</summary>
    public const string RsaPemEncrypted = """
-----BEGIN RSA PRIVATE KEY-----
Proc-Type: 4,ENCRYPTED
DEK-Info: AES-128-CBC,4D0E73C2EB5E0609C656092227794F59

BP2SFbUWP8G9FxK3o13oxv0H8o2DrfySDXjVc7MbZyFhonGxYxM4qiaZSPggw10Z
PGNYNRtU2Dhn2kHYu0Y/ysggy332LTpRcvNx5fqRYtXuv6+jOxMelp+YksscQAow
loMfh592uXxf5CYa9m9m5Zd4p+Z4BpXWy66eWlTF28zPZPha5kKbPxoZfF4QEvBb
iL2wklkQuIXrLWZvitXCcsm2Sw5RBNFqVd/b6OLW/b0n6TwzSQnkQFdKv+U8c+wS
Xf3HCUq98iY8PgbfreRsVU8eXjyPZ4nHJzpYTR5dQOTabxVu1csbY275lrJo1Esc
4i/R2wTgk6+G+3eLTd2f65uC38Ir+jB+6NYhzPSUTtwjA1SZOM/+h86lGAJ5EM0I
YJwIXNm2jmTlOHc2O604NfERIafcAKaQMqdhhpFH25gZE8GJy5F4/eyoPznnAGF0
cUNPYcuyHoQwOjJ6r7l11bqV6vXESklNuNJYgwJcNJd1PD3d+Ceu/RmrU7A7Y7lz
V66LTy7uCmyPL8G3Hbu6vkaalfSnnm/e/UfJBESZzjPEiLVZqcx5lULVhv+RzUeJ
wadJ95q6Xp9zvgdZuH5XBalj7U/NfdHytiNNNt9W+BPT438HBK+tHDLV9uk//bLM
JT8t1uDcIuJ+L6g9hBtizp1g/gJaVan1X80qc2EEs7EPCc5ZlkSzyX5lFa9PkOG+
LNXC+EP9zCbqj/5gPktwa3l57PeJALqqfZ75o41ECHnSNc7Drna0SGLQazB0/9NT
Uh8owDruSi2+O/IGzNuMV/IuS/CzJE6nyiftolwCFOPkQaS5mih95pTNy2yAQ7vT
-----END RSA PRIVATE KEY-----
""";

    /// <summary>PKCS#8 PEM RSA (1024-bit), encrypted; passphrase is "right-pass".</summary>
    public const string RsaPkcs8Encrypted = """
-----BEGIN ENCRYPTED PRIVATE KEY-----
MIIC3TBXBgkqhkiG9w0BBQ0wSjApBgkqhkiG9w0BBQwwHAQIYBWo0C68vLgCAggA
MAwGCCqGSIb3DQIJBQAwHQYJYIZIAWUDBAECBBDO50fbpicVTIbwA3xLIKMFBIIC
gPZVP+Z7pgr4/aRmsYXERjS8vRAF4JOV4ThZB7OuK301a6ikuHZ0JwHt9Ew+f0W6
BmDMEiiz/qHXCHUyERQprHvtnxEj9At4pXOsb8fMbH+E7YRuqu7SPoz4gl7XKbps
dwIL058rGeAQr6e1fiaYBlmVsil2OozzJnhbbyX5XyCInvQh5gKt4eFZitnGSF/p
x0G2xyvQrEii70eEJ0oIVAilsxvT1BgjcmkjuM7d4CuE4fitxk07XR1Vm0sy4iWT
YWsuMOV+NLCC2KyAuNUtg+2HhG1H+MnhxmamcUmSYhLrk6mcd8YG6dKaXOM23xHB
LraxwauHPQXljcRxVoPTvjte/4ssanyMRZfN4xMaj+8Tao014bYkiNpoNVxRxeUK
m9AVB8yD/JLD0xTG7tkjks4DvuPb+pSFEH0I4xIbTUH81A7FmowKDiuzVnXq8GH6
jJPrZLmTtrk4ftnx4MQgjOX0bdMLAyWqm4hXZetWuaaRMrB4ceP3OAxtOWvh2sWU
u8dF4Zv30rU2HM4KtRgSrIBcGrC4WKEIbIGcBvKGze5fIYyBBamxDiKYkrxNJ/fl
oL2xGI/ATLm/k4IgDnYJrXXNUR8R/2J5birLzW3ORm9AZdBP56e2A5R3GUgZQxFW
4lOsyTGFpo5wp4IWvEWjS6rw14/GUcXJ+Si347hiTPtiDHan+cBNXOGM0JO9GIFf
MSUyKFCdX+7wuP4MmhhbikijN2SQv9vfL3jI3tV375xVoXV8Lfx3AScyOV5neoi2
ncjjRT3RzXS3A3u6jwr5U/rcbXg1ojn2FWgngR1HobBgIMOgQFznrqRlz6BdjHlO
Y9t+luCGMZWChh9pGccY6q8=
-----END ENCRYPTED PRIVATE KEY-----
""";

    /// <summary>OpenSSH-format Ed25519, unencrypted.</summary>
    public const string Ed25519Plain = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW
QyNTUxOQAAACC9r3VWDLFLVU783gtjCLkCAqLmmffIJ+8GGraADHmgbwAAAJjL2reVy9q3
lQAAAAtzc2gtZWQyNTUxOQAAACC9r3VWDLFLVU783gtjCLkCAqLmmffIJ+8GGraADHmgbw
AAAEA6B+KCT9LSOns/REzFkNZ/barDK8pvnutxqw24HQa/iL2vdVYMsUtVTvzeC2MIuQIC
ouaZ98gn7wYatoAMeaBvAAAAEXJvb3RAaHRjaC1ydW50aW1lAQIDBA==
-----END OPENSSH PRIVATE KEY-----
""";

    /// <summary>OpenSSH-format ECDSA (nistp256), encrypted; passphrase is "right-pass".
    /// Added at B4 review follow-up: the review probed this shape live
    /// (right pass → success, wrong pass → WrongPassphrase, no pass →
    /// PassphraseRequired); the fixture pins it against SSH.NET
    /// upgrades silently drifting the classification map.</summary>
    public const string EcdsaOpenSshEncrypted = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHIAAAAGYmNyeXB0AAAAGAAAABD1DQXEgl
PAEkgEvmy+2CZ5AAAAGAAAAAEAAABoAAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlz
dHAyNTYAAABBBOdn9vpUpkfq5DJjOSj/L1NolzbhhH8I1Qm7VW1U5vItQHxONQmOEZV/H0
PxbmM5RMjPYV4P0UD22yXbm9GZnWoAAACwqrHB47ELZ8sAZ/Gk2SDRVNLO9+iotjrVkNcd
Sgt/XCT8Ac1zl/Zi/EH/WRtWh/YUOaQddd0/fs4U5wj87VPj2/4XiKeUAOtHa6HRyjzJSW
fAY/Ju8jztmM1x/iK/xUVObPaa9N9BXLa2U1Jy+xOs1zLi0SIlTF9h+Lzo8wTzsxAIltzb
aJlEL9IsrN6ZzDvbMESnv0kOmdPkKlMV/0NJj1+FnWsqVRw8Xph6SegTQ14=
-----END OPENSSH PRIVATE KEY-----
""";

    /// <summary>OpenSSH-format DSA, encrypted; passphrase is "right-pass".
    /// The sharpest classification case (B4 review, probed live):
    /// wrong passphrase → WrongPassphrase (decryption fails BEFORE the
    /// algorithm is ever judged), right passphrase →
    /// UnsupportedKeyType (decryption succeeds, THEN the algorithm is
    /// refused). Both directions are pinned in the parser tests.</summary>
    public const string DsaOpenSshEncrypted = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHIAAAAGYmNyeXB0AAAAGAAAABBvZaSmlQ
b5fuTnl9iOSunXAAAAGAAAAAEAAAGxAAAAB3NzaC1kc3MAAACBAIUfkeRrxbheBORoMlL7
Ut/8NLJtNfXzuqR+IbZ0+r5srWWR6oieZRTV/CVZAa4MPOa1YMLybw+KR4wgFr7YmpYQRr
aL/P9D8KrkF2vJ58XZDQp9czA3l5ovKlKrpCHJmqlYL9v7wNCXL6MEqXB3d0iRttglc9Wp
OXP3AzEBeJnpAAAAFQDSmVtY7AD1uBjbT6EdmF8L48/AYwAAAIAv1M9HJRscUZTpaawRoC
IqYcqj1QSTKDAPdz3GG0qZt5l5tNGBJ+kT+EYkFWqRK5Xv7Yp72JjqahOozdMYRqmp3cWv
z61tHIB9EM0zH/7kYL5aDXMSJ0m0ouDiF/znSwzrike50utGgc64mRHpXbIcIDjnYRhde6
Qb1xplGl1x+AAAAIA0sz/wfwFkK4xcoD428yckae4NsY6dM9HaHNDl1Qfi2pTDGoyTU6LL
cr1dqiATxfwrQ5vHg9Hspp5n0UqHmv2KWrnjj2dhWbnYXpv6h3qLS0SCQeb/7AFs6rA5+A
Rjm8nPhoXxmNk/IgJ9RfFSGZr/zCpkT8ThgrJMvQH3cnY2zgAAAeAEugxQt4+b6u/OR/Oi
cemd+l9th7Yaa1URz8rLo3SfZzFkNZGhogzdRi5pyxKQin97kSDCbGi4QLIrZderDFj6Ow
HUDiQgXK/95SCaUZ3Aw8vTljkYcG7HPmr0IqOCoDPgMsnCXR404uf60O0Pv6zADu+ULa28
72AgOmhJSeYF6Le6hmzeJ+wQ+GMiSKa0LCgFk4WUZzj83D3KDtX4aW+ZjOehOHGRyizbHM
nBH/r5sRl7LIaJamFPJi6+NIdjm1th9j6kmShWC3GtsTMB+PTtWj1NPBNX7GaTotxcgihP
jcpoPfYlNFt3y7yeksvz6PU1g/d3fqQN7ueWePngKBQ8/SzHcafCVqCwDqv5Ix2U835e2W
tJ4IPIgjuzIrT5E8JBwirjwFSGJPuZP+VZHKm4E6DR6N67rrPc6LTV2pN+sHb9di1MiGsG
iaeJf8k1ZIpZgSpsiJCQzPqV693UlPPYNDSxVLDoVaUS0vWKmcyWEWNRlNkhIBvA7LOJ+J
O8l6xaU/CCiJ2lovWxxcBkxKbHVKzCxdioloNquixZ+mHpt2hQL3jLbjgmUb5FgxNmfFxn
1yQSXUXRiLvzURsRwOlFKII6zxYeBDX8m9lrquFEwbtKO3kZoe8rp7nHXIq+Uq4=
-----END OPENSSH PRIVATE KEY-----
""";

    /// <summary>OpenSSH-format DSA, unencrypted — an algorithm SSH.NET refuses (UnsupportedKeyType fixture).</summary>
    public const string DsaOpenSshPlain = """
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAABsgAAAAdzc2gtZH
NzAAAAgQDHRV3CYG9jCAwXFUDXg6pt3XKBGp1A1qy3Mj2YltG9v5pm+1W2U6Q7fm69JiLp
1KKz/HQMVX/Bn8aG1vxizReL9p9YPWdmymETXyzSpi171HWU1p+MPVbGw4rtWx031Lpxnm
GG73u8cW0g0n9p5s3+N8yxrXtlWE2ahhXQTL4ZMQAAABUAq1WF1BiUTowc68LuxFshDYYT
OB0AAACAQClEWzz2OmHZ25Ub2tGGNSuRM2i5qxsm3X4fIDpXRVH/uE/g4cit8qjFiORoqC
5Fetfdi5AMmAB8cGbeY+XC1sXRqp5JHO5aXB/cp22vwdzjJyfjO0skd9XIb7g84c7SM8em
+tv36E1didx1hjisw2tdUPrxdgQqzlwxNu0ovpAAAACBAIHwlN4ohmkE3f//2PSoodG4NS
PAdDuGPkJ1jn6zMlXtLs4GtdYdu0wjTDGjIshZC98Bz378TicDpXIpUTrRjGbDlm84bK68
t8f8rCP9qEUrZ86UTrxtzB64H7MZrWbyBEjC841afvs0Uz+wljhBDCIiJPsGOi6aIsTmqS
zB9Tq6AAAB6NCQTdnQkE3ZAAAAB3NzaC1kc3MAAACBAMdFXcJgb2MIDBcVQNeDqm3dcoEa
nUDWrLcyPZiW0b2/mmb7VbZTpDt+br0mIunUorP8dAxVf8GfxobW/GLNF4v2n1g9Z2bKYR
NfLNKmLXvUdZTWn4w9VsbDiu1bHTfUunGeYYbve7xxbSDSf2nmzf43zLGte2VYTZqGFdBM
vhkxAAAAFQCrVYXUGJROjBzrwu7EWyENhhM4HQAAAIBAKURbPPY6YdnblRva0YY1K5EzaL
mrGybdfh8gOldFUf+4T+DhyK3yqMWI5GioLkV6192LkAyYAHxwZt5j5cLWxdGqnkkc7lpc
H9ynba/B3OMnJ+M7SyR31chvuDzhztIzx6b62/foTV2J3HWGOKzDa11Q+vF2BCrOXDE27S
i+kAAAAIEAgfCU3iiGaQTd///Y9Kih0bg1I8B0O4Y+QnWOfrMyVe0uzga11h27TCNMMaMi
yFkL3wHPfvxOJwOlcilROtGMZsOWbzhsrry3x/ysI/2oRStnzpROvG3MHrgfsxmtZvIESM
LzjVp++zRTP7CWOEEMIiIk+wY6LpoixOapLMH1OroAAAAUTkbuW8fqzjmsN5FsOklSFmoU
/wcAAAARcm9vdEBodGNoLXJ1bnRpbWUB
-----END OPENSSH PRIVATE KEY-----
""";
}
