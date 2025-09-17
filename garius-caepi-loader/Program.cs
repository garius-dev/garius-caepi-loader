using CsvHelper;
using CsvHelper.Configuration;
using FluentFTP;
using Google.Apis.Upload;
using Google.Cloud.BigQuery.V2;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;

var config = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")
    .Build();

string projectId = config["Google:ProjectId"]!;
string bucketName = config["Google:BucketName"]!;
string datasetId = config["Google:DatasetId"]!;
string tableId = config["Google:TableId"]!;

string urlBase = config["FtpSettings:UrlBase"]!;
string endpoint = config["FtpSettings:Endpoint"]!;

string zipName = config["FileNames:Zip"]!;
string txtName = config["FileNames:Txt"]!;
string csvName = config["FileNames:Csv"]!;
string csvZippedName = config["FileNames:CsvGz"]!;

await ProcessCaepiAsync();

bool DeleteFileIfExists(string path)
{
    try
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Erro ao deletar o arquivo '{Path.GetFileName(path)}': {ex.Message}");
        return false;
    }
}

void ConvertToCsv(string txtFilePath, string csvFilePath)
{    
    var config = new CsvConfiguration(CultureInfo.InvariantCulture)
    {
        Delimiter = ",",
        Quote = '"',
        Encoding = System.Text.Encoding.UTF8,
        // Força que todos os campos sejam escritos com aspas
        ShouldQuote = args => true,
    };

    using var writer = new StreamWriter(csvFilePath, false, Encoding.UTF8);
    using var csv = new CsvWriter(writer, config);

    // Este pipeline processa o arquivo de forma contínua (streaming)
    var processedLines = File.ReadLines(txtFilePath)
        .AsParallel()
        .AsOrdered() // Garante que a ordem original do arquivo seja mantida
        .Select(line =>
        {
            var fields = line.Split('|');

            if (fields.Length > 19) return null;

            // Garante que a linha tenha colunas suficientes antes de tentar converter a data
            if (fields.Length > 1 && DateTime.TryParseExact(fields[1], "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                fields[1] = dt.ToString("yyyy-MM-dd");
            }

            return fields;
        })
        .Where(fields => fields != null); // Descarta as linhas inválidas

    // Escreve os registros no CSV à medida que são processados
    foreach (var fields in processedLines)
    {
        foreach (var field in fields!)
        {
            csv.WriteField(field);
        }
        csv.NextRecord();
    }
}

TableSchemaBuilder GetTableSchema()
{
    var schema = new TableSchemaBuilder {
        { "NrRegistroCA", BigQueryDbType.String },
        { "DataValidade", BigQueryDbType.Date },
        { "Situacao", BigQueryDbType.String },
        { "NrDoProcesso", BigQueryDbType.String },
        { "Cnpj", BigQueryDbType.String },
        { "RazaoSocial", BigQueryDbType.String },
        { "Natureza", BigQueryDbType.String },
        { "Equipamento", BigQueryDbType.String },
        { "DescricaoEquipamento", BigQueryDbType.String },
        { "MarcaCA", BigQueryDbType.String },
        { "Referencia", BigQueryDbType.String },
        { "Cor", BigQueryDbType.String },
        { "AprovadoParaLaudo", BigQueryDbType.String },
        { "RestricaoLaudo", BigQueryDbType.String },
        { "ObservacaoAnaliseLaudo", BigQueryDbType.String },
        { "CnpjLaboratorio", BigQueryDbType.String },
        { "RazaoSocialLaboratorio", BigQueryDbType.String },
        { "NrLaudo", BigQueryDbType.String },
        { "Norma", BigQueryDbType.String }
    };

    return schema;
}

async Task ProcessCaepiAsync()
{
    var sw = Stopwatch.StartNew();
    Console.WriteLine($"Iniciando processamento do CAEPI em {DateTime.Now}...");

    string zipFilePath = Path.Combine(Directory.GetCurrentDirectory(), zipName);
    string txtFilePath = Path.Combine(Directory.GetCurrentDirectory(), txtName);
    string csvFilePath = Path.Combine(Directory.GetCurrentDirectory(), csvName);
    string csvZippedFilePath = Path.Combine(Directory.GetCurrentDirectory(), csvZippedName);

    DeleteFileIfExists(zipFilePath);
    DeleteFileIfExists(txtFilePath);
    DeleteFileIfExists(csvFilePath);

    try
    {
        if (!File.Exists(zipFilePath))
        {
            using (var ftpClient = new AsyncFtpClient(urlBase))
            {
                await ftpClient.Connect();
                await ftpClient.DownloadFile(zipFilePath, $"/{endpoint}{zipName}");
            }

            Console.WriteLine($"Arquivo '{zipName}' baixado com sucesso via FTP...");
        }
    }
    catch (Exception ex)
    {
        sw.Stop();
        Console.WriteLine($"Erro ao baixar o arquivo via FTP: {ex.Message}");
        return;
    }

    try
    {
        if (!File.Exists(txtFilePath))
        {
            ZipFile.ExtractToDirectory(zipFilePath, ".");
            DeleteFileIfExists(zipFilePath);
            Console.WriteLine($"Arquivo '{zipName}' extraído para '{txtName}' com sucesso...");
        }
    }
    catch (Exception ex)
    {
        sw.Stop();
        Console.WriteLine($"Erro ao extrair o arquivo ZIP: {ex.Message}");
        return;
    }

    try
    {
        if (!File.Exists(csvFilePath))
        {
            ConvertToCsv(txtFilePath, csvFilePath);
            Console.WriteLine($"Arquivo '{txtName}' convertido para CSV com sucesso...");

            DeleteFileIfExists(txtFilePath);
        }
    }
    catch (Exception ex)
    {
        sw.Stop();
        Console.WriteLine($"Erro ao processar o arquivo TXT para CSV: {ex.Message}");
        return;
    }

    try
    {
        await UploadFileResumableAsync(bucketName, csvZippedName, csvFilePath, csvZippedFilePath);
    }
    catch (Exception ex)
    {
        sw.Stop();
        Console.WriteLine($"Erro ao fazer upload do arquivo para GCS: {ex.Message}");
        return;
    }

    try
    {
        var schema = GetTableSchema();
        await LoadCsvToBigQueryAsync(projectId, datasetId, tableId, csvZippedName, schema);
    }
    catch (Exception ex)
    {
        sw.Stop();
        Console.WriteLine($"Erro ao carregar os dados para o BigQuery: {ex.Message}");
        return;
    }

    sw.Stop();
    DeleteFileIfExists(csvFilePath);
    DeleteFileIfExists(csvZippedFilePath);
    Console.WriteLine($"Processamento concluído em {sw.Elapsed.TotalSeconds:F2} segundos.");
}

async Task UploadFileResumableAsync(
    string bucketName,
    string objectName,
    string localFilePath,
    string localZippedFilePath,
    CancellationToken cancellationToken = default)
{
    if (!File.Exists(localFilePath))
        throw new FileNotFoundException("Arquivo não encontrado.", localFilePath);

    if (File.Exists(localZippedFilePath))
        File.Delete(localZippedFilePath);

    using (var original = File.OpenRead(localFilePath))
    using (var compressed = File.Create(localZippedFilePath))
    using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal))
    {
        await original.CopyToAsync(gzip, cancellationToken);
    }

    FileInfo fi_original = new FileInfo(localFilePath);
    FileInfo fi_final = new FileInfo(localZippedFilePath);

    string mb_original = (fi_original.Length / 1024.0 / 1024.0).ToString("F2") + " MB";
    string mb_final = (fi_final.Length / 1024.0 / 1024.0).ToString("F2") + " MB";

    Console.WriteLine($"Arquivo comprimido: {Path.GetFileName(localZippedFilePath)} ({mb_original} -> {mb_final})");

    var storage = StorageClient.Create();

    var obj = new Google.Apis.Storage.v1.Data.Object
    {
        Bucket = bucketName,
        Name = objectName,
        ContentType = "text/csv"
    };

    using var fileStream = File.OpenRead(localZippedFilePath);
    var uploader = storage.Service.Objects.Insert(obj, bucketName, fileStream, "text/csv");

    // Recomenda-se chunks grandes (5-10MB) para melhor performance
    uploader.ChunkSize = 10 * 1024 * 1024; // 10 MB

    // Log de progresso
    var sw = Stopwatch.StartNew();
    uploader.ProgressChanged += progress =>
    {
        Console.WriteLine($"[{DateTime.Now:T}] {progress.Status}: {progress.BytesSent / 1024 / 1024} MB enviados");
    };

    Console.WriteLine($"Iniciando upload resumable de {objectName} para gs://{bucketName}/{objectName}...");

    var result = await uploader.UploadAsync(cancellationToken);

    sw.Stop();

    if (result.Status == UploadStatus.Completed)
        Console.WriteLine($"Upload concluído em {sw.Elapsed.TotalSeconds:F2} segundos.");
    else
        throw new Exception($"Upload falhou: {result.Exception}");
}

async Task LoadCsvToBigQueryAsync(
        string projectId,
        string datasetId,
        string tableId,
        string objectName,
        TableSchemaBuilder schemaBuilder)
{
    if (string.IsNullOrWhiteSpace(projectId))
        throw new ArgumentException("ProjectId é obrigatório.", nameof(projectId));
    if (string.IsNullOrWhiteSpace(datasetId))
        throw new ArgumentException("DatasetId é obrigatório.", nameof(datasetId));
    if (string.IsNullOrWhiteSpace(tableId))
        throw new ArgumentException("TableId é obrigatório.", nameof(tableId));
    if (schemaBuilder == null)
        throw new ArgumentNullException(nameof(schemaBuilder));

    string gcsUri = $"gs://{bucketName}/{objectName}";

    var client = BigQueryClient.Create(projectId);

    var tableRef = client.GetTableReference(datasetId, tableId);

    var options = new CreateLoadJobOptions
    {
        WriteDisposition = WriteDisposition.WriteTruncate,
        SourceFormat = FileFormat.Csv,
        SkipLeadingRows = 1
    };

    Console.WriteLine($"Iniciando load job de {gcsUri} para {datasetId}.{tableId}...");

    var job = await client.CreateLoadJobAsync(
        gcsUri,
        tableRef,
        schemaBuilder.Build(),
        options
    );

    // Espera o job terminar
    job = await job.PollUntilCompletedAsync();

    if (job.Status.State == "DONE" && job.Status.Errors == null)
    {
        Console.WriteLine("Load para Big Query concluído com sucesso!");
    }
    else
    {
        throw new Exception($"Load falhou: {job.Status.Errors?[0]?.Message}");
    }
}