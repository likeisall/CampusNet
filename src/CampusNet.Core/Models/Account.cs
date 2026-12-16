namespace CampusNet.Core.Models;

public sealed class Account
{
    public int LineNo { get; set; }
    public string Name { get; set; } = "";
    public string ID { get; set; } = "";
    public string Carrier { get; set; } = "校园网";
    public string Full { get; set; } = "";
    public string Password { get; set; } = "";
    public string? PreservedCiphertext { get; set; }

    public bool HasUndecryptablePassword => string.IsNullOrEmpty(Password) && !string.IsNullOrEmpty(PreservedCiphertext);
    public string Label => $"{Name}（{Full} / {Carrier}）";

    public Account Clone() => new()
    {
        LineNo = LineNo,
        Name = Name,
        ID = ID,
        Carrier = Carrier,
        Full = Full,
        Password = Password,
        PreservedCiphertext = PreservedCiphertext
    };
}
