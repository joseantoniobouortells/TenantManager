using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-050: editar un gasto, ir a otra pestaña y volver.
// MainWindow.TabControl_SelectionChanged llama a MainViewModel.RefreshAll, que para Gastos
// llama a ExpenseList.LoadInvoices(SelectedProperty.Id). Una llamada al salir y otra al volver.
public class ExpenseEditAcrossReloadTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly ExpenseInvoiceListViewModel _vm;
    private readonly int _propertyId;
    private readonly int _otherPropertyId;
    private readonly int _originalCategoryId;
    private readonly int _newCategoryId;
    private readonly int _invoiceId;

    public ExpenseEditAcrossReloadTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        _db = new AppDbContext(_options);
        _db.Database.EnsureCreated();

        var property = new Property { Name = "Vivienda Ficticia Uno" };
        var other = new Property { Name = "Vivienda Ficticia Dos" };
        var original = new ExpenseCategory { Name = "Categoría Inventada A", IsChargeable = false };
        var changed = new ExpenseCategory { Name = "Categoría Inventada B", IsChargeable = true };
        _db.Properties.AddRange(property, other);
        _db.ExpenseCategories.AddRange(original, changed);
        _db.SaveChanges();
        var invoice = new ExpenseInvoice
        {
            PropertyId = property.Id, CategoryId = original.Id, Concept = "Revisión ficticia",
            Year = 2025, Month = 3, Amount = 40.10m, Notes = "nota inicial",
            FilePath = "inicial.pdf", FileContent = new byte[] { 1, 2, 3 }
        };
        _db.ExpenseInvoices.Add(invoice);
        _db.SaveChanges();

        _propertyId = property.Id;
        _otherPropertyId = other.Id;
        _originalCategoryId = original.Id;
        _newCategoryId = changed.Id;
        _invoiceId = invoice.Id;

        _vm = new ExpenseInvoiceListViewModel(_db);
        _vm.LoadInvoices(_propertyId);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // Avalonia pone a null la selección de un ListBox o ComboBox cuando su lista se vacía con Clear().
    private void SimulateControlsClearingSelection()
    {
        OnReset(_vm.Invoices, () => _vm.SelectedInvoice = null);
        OnReset(_vm.AvailableCategories, () => _vm.EditCategory = null);
        OnReset(_vm.FilterCategories, () => _vm.SelectedFilterCategory = null);
    }

    private static void OnReset<T>(ObservableCollection<T> list, Action action) =>
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) action();
        };

    private void LeaveTabAndComeBack()
    {
        _vm.LoadInvoices(_propertyId);
        _vm.LoadInvoices(_propertyId);
    }

    private void StartEditing() => _vm.SelectedInvoice = _vm.Invoices.Single(i => i.Id == _invoiceId);

    private void TypeChanges()
    {
        _vm.EditConcept = "Reparación imaginaria";
        _vm.EditCategory = _vm.AvailableCategories.Single(c => c.Id == _newCategoryId);
        _vm.EditYear = 2026;
        _vm.EditMonth = 11;
        _vm.EditAmount = 1234.57m;
        _vm.EditNotes = "nota cambiada";
        _vm.EditFilePath = "cambiado.pdf";
        _vm.EditFileContent = new byte[] { 9, 8, 7, 6 };
    }

    private System.Collections.Generic.List<ExpenseInvoice> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.ExpenseInvoices.AsNoTracking().OrderBy(i => i.Id).ToList();
    }

    private void AssertStoredChanges(ExpenseInvoice stored)
    {
        Assert.Equal("Reparación imaginaria", stored.Concept);
        Assert.Equal(_newCategoryId, stored.CategoryId);
        Assert.Equal(2026, stored.Year);
        Assert.Equal(11, stored.Month);
        Assert.Equal(1234.57m, stored.Amount);
        Assert.Equal("nota cambiada", stored.Notes);
        Assert.Equal("cambiado.pdf", stored.FilePath);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, stored.FileContent);
        Assert.Equal(_propertyId, stored.PropertyId);
    }

    private void AssertStoredOriginal(ExpenseInvoice stored)
    {
        Assert.Equal("Revisión ficticia", stored.Concept);
        Assert.Equal(_originalCategoryId, stored.CategoryId);
        Assert.Equal(2025, stored.Year);
        Assert.Equal(3, stored.Month);
        Assert.Equal(40.10m, stored.Amount);
        Assert.Equal("nota inicial", stored.Notes);
        Assert.Equal("inicial.pdf", stored.FilePath);
        Assert.Equal(new byte[] { 1, 2, 3 }, stored.FileContent);
        Assert.Equal(_propertyId, stored.PropertyId);
    }

    // Criterio 1
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditSurvivesTabChangeAndIsSaved(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredChanges(Assert.Single(Stored()));
    }

    // Criterio 1, valores vacíos
    [Fact]
    public void ClearedNotesAndFileAreSavedAfterTabChange()
    {
        StartEditing();
        _vm.EditNotes = null;
        _vm.ClearFileCommand.Execute(null);

        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Assert.Single(Stored());
        Assert.Equal(string.Empty, stored.Notes);
        Assert.Equal(string.Empty, stored.FilePath);
        Assert.Null(stored.FileContent);
    }

    // Criterio 2
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormKeepsTypedValuesAfterTabChange(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        LeaveTabAndComeBack();

        Assert.True(_vm.IsEditing);
        Assert.Equal("Reparación imaginaria", _vm.EditConcept);
        Assert.Equal(2026m, _vm.EditYear);
        Assert.Equal(11m, _vm.EditMonth);
        Assert.Equal(1234.57m, _vm.EditAmount);
        Assert.Equal("nota cambiada", _vm.EditNotes);
        Assert.Equal("cambiado.pdf", _vm.EditFilePath);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, _vm.EditFileContent);
        Assert.NotNull(_vm.EditCategory);
        Assert.Equal(_newCategoryId, _vm.EditCategory!.Id);
        // El desplegable solo puede mostrar un elemento de su propia lista.
        Assert.Contains(_vm.EditCategory, _vm.AvailableCategories);
    }

    // Criterio 3
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HalfWrittenNewExpenseIsCreatedOnce(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        _vm.NewInvoiceCommand.Execute(null);
        TypeChanges();

        LeaveTabAndComeBack();
        Assert.True(_vm.IsEditing);
        Assert.Equal("Reparación imaginaria", _vm.EditConcept);
        Assert.Equal(1234.57m, _vm.EditAmount);
        _vm.SaveInvoiceCommand.Execute(null);
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredOriginal(stored[0]);
        AssertStoredChanges(stored[1]);
    }

    // Criterio 4: la búsqueda deja fuera el gasto en edición
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditedExpenseOutsideSearchIsSaved(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();
        _vm.SearchQuery = "texto que no aparece";
        Assert.Empty(_vm.Invoices);

        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredChanges(Assert.Single(Stored()));
    }

    // Criterio 4: filtro de categoría que deja fuera el gasto en edición
    [Fact]
    public void EditedExpenseOutsideCategoryFilterIsSaved()
    {
        StartEditing();
        TypeChanges();
        _vm.SelectedFilterCategory = _vm.FilterCategories.Single(c => c.Id == _newCategoryId);
        Assert.Empty(_vm.Invoices);

        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredChanges(Assert.Single(Stored()));
    }

    // Criterio 5
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditWithoutTabChangeIsSaved(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredChanges(Assert.Single(Stored()));
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelSavesNothing(bool changeTabFirst)
    {
        StartEditing();
        TypeChanges();
        if (changeTabFirst) LeaveTabAndComeBack();

        _vm.CancelEditCommand.Execute(null);
        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredOriginal(Assert.Single(Stored()));
        Assert.False(_vm.IsEditing);
    }

    private void AssertFormKeepsChanges()
    {
        Assert.True(_vm.IsEditing);
        Assert.Equal("Reparación imaginaria", _vm.EditConcept);
        Assert.Equal(2026m, _vm.EditYear);
        Assert.Equal(11m, _vm.EditMonth);
        Assert.Equal(1234.57m, _vm.EditAmount);
        Assert.Equal("nota cambiada", _vm.EditNotes);
        Assert.Equal("cambiado.pdf", _vm.EditFilePath);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, _vm.EditFileContent);
        Assert.NotNull(_vm.EditCategory);
        Assert.Equal(_newCategoryId, _vm.EditCategory!.Id);
        Assert.Contains(_vm.EditCategory, _vm.AvailableCategories);
    }

    // El formulario recuerda su vivienda: con otra cargada, guardar no escribe ni lo cierra.
    // Al volver a la original se guarda con normalidad.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingPropertyWithOpenEditLeavesBothPropertiesUntouched(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        Assert.True(_vm.IsEditing);
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredOriginal(Assert.Single(Stored()));
        AssertFormKeepsChanges();

        _vm.LoadInvoices(_propertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredChanges(Assert.Single(Stored()));
        Assert.False(_vm.IsEditing);
    }

    [Fact]
    public void AddNewInvoicesKeepsOpenEdit()
    {
        StartEditing();
        TypeChanges();
        using (var other = new AppDbContext(_options))
        {
            other.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = _propertyId, CategoryId = _originalCategoryId,
                Concept = "Alta externa ficticia", Year = 2024, Month = 1, Amount = 0.01m
            });
            other.SaveChanges();
        }

        _vm.AddNewInvoices(_propertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredChanges(stored[0]);
        Assert.Equal("Alta externa ficticia", stored[1].Concept);
        Assert.Equal(0.01m, stored[1].Amount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteExpenseRemovesIt(bool changeTabWhileEditing)
    {
        StartEditing();
        if (changeTabWhileEditing) LeaveTabAndComeBack();

        _vm.DeleteInvoiceCommand.Execute(_vm.Invoices.Single());
        _vm.ConfirmDeleteInvoiceCommand.Execute(null);

        Assert.Empty(Stored());
        Assert.False(_vm.IsEditing);
    }

    // Criterio 6. Comportamiento actual: ni error ni gasto nuevo, y el formulario se cierra.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingExpenseDeletedMeanwhileCreatesNothing(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();
        using (var other = new AppDbContext(_options))
        {
            other.ExpenseInvoices.Remove(other.ExpenseInvoices.Single(i => i.Id == _invoiceId));
            other.SaveChanges();
        }

        LeaveTabAndComeBack();
        var error = Record.Exception(() => _vm.SaveInvoiceCommand.Execute(null));

        Assert.Null(error);
        Assert.Empty(Stored());
    }

    private int AddStoredExpense(int propertyId)
    {
        using var other = new AppDbContext(_options);
        var invoice = new ExpenseInvoice
        {
            PropertyId = propertyId, CategoryId = _originalCategoryId, Concept = "Gasto ficticio vecino",
            Year = 2024, Month = 12, Amount = 0.05m, Notes = "nota vecina",
            FilePath = "vecino.pdf", FileContent = new byte[] { 4, 5 }
        };
        other.ExpenseInvoices.Add(invoice);
        other.SaveChanges();
        return invoice.Id;
    }

    private void AssertNeighbourUntouched(ExpenseInvoice stored, int propertyId)
    {
        Assert.Equal(propertyId, stored.PropertyId);
        Assert.Equal(_originalCategoryId, stored.CategoryId);
        Assert.Equal("Gasto ficticio vecino", stored.Concept);
        Assert.Equal(2024, stored.Year);
        Assert.Equal(12, stored.Month);
        Assert.Equal(0.05m, stored.Amount);
        Assert.Equal("nota vecina", stored.Notes);
        Assert.Equal("vecino.pdf", stored.FilePath);
        Assert.Equal(new byte[] { 4, 5 }, stored.FileContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditIsSavedInItsRecordAfterVisitingAnotherProperty(bool controlsClearSelection)
    {
        AddStoredExpense(_otherPropertyId);
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        _vm.LoadInvoices(_propertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredChanges(stored[0]);
        AssertNeighbourUntouched(stored[1], _otherPropertyId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingWhileAnotherPropertyIsLoadedWritesNothing(bool controlsClearSelection)
    {
        AddStoredExpense(_otherPropertyId);
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredOriginal(stored[0]);
        AssertNeighbourUntouched(stored[1], _otherPropertyId);
        AssertFormKeepsChanges();

        _vm.LoadInvoices(_propertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredChanges(stored[0]);
        AssertNeighbourUntouched(stored[1], _otherPropertyId);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewExpenseStartedInOnePropertyIsCreatedOnlyThere(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        _vm.NewInvoiceCommand.Execute(null);
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredOriginal(Assert.Single(Stored()));
        AssertFormKeepsChanges();

        _vm.LoadInvoices(_propertyId);
        _vm.SaveInvoiceCommand.Execute(null);
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredOriginal(stored[0]);
        AssertStoredChanges(stored[1]);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CancelWithAnotherPropertyLoadedClosesAndNewExpenseGoesThere(bool newForm, bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        if (newForm) _vm.NewInvoiceCommand.Execute(null);
        else StartEditing();
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        _vm.CancelEditCommand.Execute(null);

        Assert.False(_vm.IsEditing);
        AssertStoredOriginal(Assert.Single(Stored()));

        _vm.NewInvoiceCommand.Execute(null);
        TypeChanges();
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredOriginal(stored[0]);
        Assert.Equal(_otherPropertyId, stored[1].PropertyId);
        Assert.Equal("Reparación imaginaria", stored[1].Concept);
        Assert.Equal(_newCategoryId, stored[1].CategoryId);
        Assert.Equal(1234.57m, stored[1].Amount);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningExpenseOfAnotherPropertySavesThereOnly(bool controlsClearSelection)
    {
        var neighbourId = AddStoredExpense(_otherPropertyId);
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();

        _vm.LoadInvoices(_otherPropertyId);
        _vm.SelectedInvoice = _vm.Invoices.Single(i => i.Id == neighbourId);
        _vm.EditConcept = "Cambio en la vecina ficticia";
        _vm.EditAmount = 0.07m;
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredOriginal(stored[0]);
        Assert.Equal(neighbourId, stored[1].Id);
        Assert.Equal(_otherPropertyId, stored[1].PropertyId);
        Assert.Equal("Cambio en la vecina ficticia", stored[1].Concept);
        Assert.Equal(0.07m, stored[1].Amount);
        Assert.Equal(_originalCategoryId, stored[1].CategoryId);
        Assert.Equal(2024, stored[1].Year);
        Assert.Equal(12, stored[1].Month);
        Assert.Equal("nota vecina", stored[1].Notes);
        Assert.Equal("vecino.pdf", stored[1].FilePath);
        Assert.Equal(new byte[] { 4, 5 }, stored[1].FileContent);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChosenCategoryDeletedMeanwhileIsNotReplaced(bool controlsClearSelection)
    {
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();
        using (var other = new AppDbContext(_options))
        {
            other.ExpenseCategories.Remove(other.ExpenseCategories.Single(c => c.Id == _newCategoryId));
            other.SaveChanges();
        }

        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        AssertStoredOriginal(Assert.Single(Stored()));
        Assert.True(_vm.IsEditing);
        Assert.Null(_vm.EditCategory);
        Assert.Equal("Reparación imaginaria", _vm.EditConcept);
        Assert.Equal(1234.57m, _vm.EditAmount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingThenEditingAnotherExpenseWritesEachRecord(bool controlsClearSelection)
    {
        var secondId = AddStoredExpense(_propertyId);
        _vm.LoadInvoices(_propertyId);
        if (controlsClearSelection) SimulateControlsClearingSelection();
        StartEditing();
        TypeChanges();
        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        _vm.SelectedInvoice = _vm.Invoices.Single(i => i.Id == secondId);
        _vm.EditConcept = "Segundo cambio ficticio";
        _vm.EditAmount = 0.07m;
        LeaveTabAndComeBack();
        _vm.SaveInvoiceCommand.Execute(null);

        var stored = Stored();
        Assert.Equal(2, stored.Count);
        AssertStoredChanges(stored[0]);
        Assert.Equal(secondId, stored[1].Id);
        Assert.Equal(_propertyId, stored[1].PropertyId);
        Assert.Equal("Segundo cambio ficticio", stored[1].Concept);
        Assert.Equal(0.07m, stored[1].Amount);
        Assert.Equal(_originalCategoryId, stored[1].CategoryId);
        Assert.Equal(2024, stored[1].Year);
        Assert.Equal(12, stored[1].Month);
        Assert.Equal("nota vecina", stored[1].Notes);
        Assert.Equal("vecino.pdf", stored[1].FilePath);
        Assert.Equal(new byte[] { 4, 5 }, stored[1].FileContent);
    }
}
