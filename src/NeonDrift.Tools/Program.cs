using NeonDrift.Tools;

const string Usage =
    """
    霓虹漂移运维工具

      export-pg [输出文件]     从旧 CloudBase PostgREST 导出业务表为 JSON
                               环境变量：CB_PUBLISHABLE_KEY（必填）、CB_ENV_ID
      import-pg <JSON 文件>    把导出的 JSON 导入 MySQL，可重复执行
                               环境变量：DB_HOST DB_PORT DB_USER DB_PASSWORD DB_NAME
      smoke [地址]             对运行中的接口做核心链路冒烟（会写入测试数据）
                               默认 http://127.0.0.1:8787，也可用 BASE_URL 指定
    """;

try
{
    return args switch
    {
        ["export-pg", .. var rest] => await PgExport.RunAsync(rest.FirstOrDefault() ?? Env.Get("OUT_FILE", "pg-export.json")),
        ["import-pg", var file] => await PgImport.RunAsync(file),
        ["smoke", .. var rest] => await SmokeTest.RunAsync(rest.FirstOrDefault() ?? Env.Get("BASE_URL", "http://127.0.0.1:8787")),
        _ => ShowUsage(),
    };
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static int ShowUsage()
{
    Console.Error.WriteLine(Usage);
    return 2;
}
