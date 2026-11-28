using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Diagnostics;

namespace CloudflaredTunnelGUI.Services
{
    public class FirebaseService
    {
        private readonly string _databaseUrl;
        private readonly string _apiKey;
        private readonly HttpClient _httpClient;

        public FirebaseService(string databaseUrl, string apiKey = null)
        {
            _databaseUrl = databaseUrl?.TrimEnd('/');
            _apiKey = apiKey;
            _httpClient = new HttpClient();
            _httpClient.Timeout = TimeSpan.FromSeconds(15);
        }

        public async Task<bool> TestConnectionAsync()
        {
            try
            {
                var testData = new
                {
                    timestamp = GetPreciseTimestamp(),
                    test = true
                };

                var result = await SetDataAsync("test", testData);
                return result;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase connection test failed: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> SetDataAsync(string path, object data)
        {
            try
            {
                var url = BuildUrl(path);
                var json = JsonConvert.SerializeObject(data, Formatting.None);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await _httpClient.PutAsync(url, content);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase SetData error: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> UpdateDataAsync(string path, object data)
        {
            try
            {
                var url = BuildUrl(path);
                var json = JsonConvert.SerializeObject(data, Formatting.None);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await _httpClient.SendAsync(new HttpRequestMessage(new HttpMethod("PATCH"), url)
                {
                    Content = content
                });

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase UpdateData error: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> PushToHistoryAsync(object data)
        {
            try
            {
                var url = BuildUrl("tunnel_history");
                var json = JsonConvert.SerializeObject(data, Formatting.None);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await _httpClient.PostAsync(url, content);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase PushToHistory error: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> DeleteDataAsync(string path)
        {
            try
            {
                var response = await _httpClient.DeleteAsync(BuildUrl(path));
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase DeleteData error: {ex.Message}");
                return false;
            }
        }

        public async Task<T> GetDataAsync<T>(string path)
        {
            try
            {
                var url = BuildUrl(path);
                var response = await _httpClient.GetAsync(url);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync();
                    return JsonConvert.DeserializeObject<T>(json);
                }

                return default(T);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Firebase GetData error: {ex.Message}");
                return default(T);
            }
        }

        private string BuildUrl(string path)
        {
            var url = $"{_databaseUrl}/{path.TrimStart('/')}.json";
            if (!string.IsNullOrEmpty(_apiKey))
            {
                url += "?auth=" + Uri.EscapeDataString(_apiKey);
            }
            return url;
        }

        private string GetPreciseTimestamp()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }

    // Updated data classes to match the Firebase structure
    public class TunnelFirebaseData
    {
        public string url { get; set; }
        public string name { get; set; }
        public int local_port { get; set; }
        public string protocol { get; set; }
        public string status { get; set; }
        public string created_at { get; set; }
        public string updated_at { get; set; }
        public bool is_healthy { get; set; }
        public int health_check_count { get; set; }
    }

    public class TunnelHistoryData
    {
        public string url { get; set; }
        public string name { get; set; }
        public int local_port { get; set; }
        public string created_at { get; set; }
    }
}
