using System.ComponentModel.DataAnnotations;
using SportRental.Shared.Validation;

namespace SportRental.Shared.Models
{
    public class CustomerDto
    {
        public Guid Id { get; set; }
        
        [Required(ErrorMessage = "Imię i nazwisko jest wymagane.")]
        [StringLength(100, ErrorMessage = "Imię i nazwisko może mieć maksymalnie {1} znaków.")]
        public string FullName { get; set; } = string.Empty;
        
        [Required(ErrorMessage = "Adres e-mail jest wymagany.")]
        [EmailAddress(ErrorMessage = "Podaj poprawny adres e-mail.")]
        public string Email { get; set; } = string.Empty;
        
        [Required(ErrorMessage = "Numer telefonu jest wymagany.")]
        [Phone(ErrorMessage = "Podaj poprawny numer telefonu.")]
        public string PhoneNumber { get; set; } = string.Empty;
        
        [StringLength(200, ErrorMessage = "Adres może mieć maksymalnie {1} znaków.")]
        public string? Address { get; set; }
        
        [StringLength(50, ErrorMessage = "Numer dokumentu może mieć maksymalnie {1} znaków.")]
        public string? DocumentNumber { get; set; }

        [StringLength(200, ErrorMessage = "Nazwa firmy może mieć maksymalnie {1} znaków.")]
        public string? CompanyName { get; set; }

        [ValidPolishNip]
        [StringLength(20, ErrorMessage = "NIP może mieć maksymalnie {1} znaków.")]
        public string? Nip { get; set; }
        
        public string? Notes { get; set; }
    }
    
    // Only the editable profile fields shown to this customer. Administrative
    // notes, staff tags and review preferences are independent of this edit.
    public sealed record CustomerProfileSnapshot(
        string FullName, string Email, string PhoneNumber, string? Address,
        string? DocumentNumber, string? CompanyName, string? Nip)
    {
        public static CustomerProfileSnapshot From(CustomerDto dto) => new(
            dto.FullName, dto.Email, dto.PhoneNumber, dto.Address, dto.DocumentNumber, dto.CompanyName, dto.Nip);

        public bool Matches(CustomerProfileSnapshot current, bool keepInvoiceDetails) =>
            keepInvoiceDetails
                ? (this with { CompanyName = current.CompanyName, Nip = current.Nip }) == current
                : this == current;
        public const string ConflictCode = "customer.profile_changed";
        public const string ConflictMessage = "Dane w profilu zmieniły się w innym oknie. Wczytaj aktualny profil przed zapisem.";
    }

    public class CreateCustomerRequest
    {
        public CustomerProfileSnapshot? ExpectedProfile { get; set; }
        public bool KeepInvoiceDetails { get; set; }

        [Required(ErrorMessage = "Imię i nazwisko jest wymagane.")]
        [StringLength(100, ErrorMessage = "Imię i nazwisko może mieć maksymalnie {1} znaków.")]
        public string FullName { get; set; } = string.Empty;
        
        [Required(ErrorMessage = "Adres e-mail jest wymagany.")]
        [EmailAddress(ErrorMessage = "Podaj poprawny adres e-mail.")]
        public string Email { get; set; } = string.Empty;
        
        [Required(ErrorMessage = "Numer telefonu jest wymagany.")]
        [Phone(ErrorMessage = "Podaj poprawny numer telefonu.")]
        public string PhoneNumber { get; set; } = string.Empty;
        
        [StringLength(200, ErrorMessage = "Adres może mieć maksymalnie {1} znaków.")]
        public string? Address { get; set; }
        
        [StringLength(50, ErrorMessage = "Numer dokumentu może mieć maksymalnie {1} znaków.")]
        public string? DocumentNumber { get; set; }

        [StringLength(200, ErrorMessage = "Nazwa firmy może mieć maksymalnie {1} znaków.")]
        public string? CompanyName { get; set; }

        [ValidPolishNip]
        [StringLength(20, ErrorMessage = "NIP może mieć maksymalnie {1} znaków.")]
        public string? Nip { get; set; }
        
        public string? Notes { get; set; }
    }
}
