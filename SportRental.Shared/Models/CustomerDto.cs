using System.ComponentModel.DataAnnotations;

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
        
        public string? Notes { get; set; }
    }
    
    public class CreateCustomerRequest
    {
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
        
        public string? Notes { get; set; }
    }
}