# OpenSauce 開発者向けREADME

Linux向けのプロセス管理ツールです。TOMLに書いたコマンドを起動し、ヘルス監視・再起動・停止を行います。ローカルWebダッシュボードで設定とログも管理できます。
マニフェスト形式として `.toml`、コメントや末尾カンマを許可する `.jsonc`、C#スクリプトの `.csx` を利用できます。

## 必要なもの

- Linux
- .NET 11 SDK

## はじめる

```bash
cp examples/.toshil.toml.example .toshil.toml
# .toshil.toml の cmd / port を環境に合わせて編集

dotnet run --project src/OpenSauce -- validate
sauce install
sauce apply -f .toshil.toml
```

`apply` はバックグラウンドで起動します。サービス状態は `sauce get service`、ログは `sauce logs [サービス名]` で確認できます。フォアグラウンドで起動する場合は `--foreground` を付けます。`run` はフォアグラウンド起動です。

## systemd ユーザーサービス

```bash
sauce install
systemctl --user status toshil-sauce.service
sauce apply -f .toshil.toml
```

`sauce install` は `toshil-sauce.service` をユーザー systemd に登録して起動します。設定なしで待機し、`sauce apply -f` で渡した設定を `~/.config/opensauce/` に保存してサービスを起動します。デーモンの再起動時は保存済み設定を読み直します。ログは `sauce logs` のほか `journalctl --user -u toshil-sauce.service` でも確認できます。
既存の `toshil-sauce.service` がある場合は、上書きするか確認します。

systemdを使わない場合は、`sauce daemon-start` でデーモンをバックグラウンド起動し、`sauce daemon-stop` で停止できます。`sauce stop service [サービス名]` は管理対象サービスを停止し、`sauce delete service [サービス名]` は停止して削除します。名前を省略すると全サービスを対象にします。

ユーザーのログアウト後もサービスを動かし続けるには、管理者が `loginctl enable-linger <ユーザー名>` を有効にする必要があります。ネットワークデーモン `toshil-network` はまだ実装していないため、インストールしません。

## マニフェストの適用と確認

```bash
# TOML、JSONC、またはCSXを適用
sauce -f ./service.toshil.jsonc
sauce apply -f ./service.toshil.jsonc
sauce apply -f ./service.toshil.jsonc --foreground

# 起動中のサービス状態とログを確認
sauce get service
sauce get service web
sauce logs
sauce logs web

# 指定マニフェストを確認
sauce validate ./service.toshil.jsonc
```

## ロケール

```bash
sauce locale ja
sauce locale us
sauce --help
sauce man
```

ロケールは `~/.config/opensauce/locale` に保存され、CLIと起動中のダッシュボードへ適用されます。

ダッシュボードは既定で `http://127.0.0.1:5891/` を提供します。

```bash
dotnet run --project src/OpenSauce -- run .toshil.toml --dashboard 5891
```

## 設定例

```toml
[web]
cmd = "node server.js"
working_directory = "."
port = 3000
restart = "always"
health = "/api/health"
ready_timeout = "20s"
health_interval = "5s"
health_failures = 3
stop_grace_period = "10s"

[web.env]
NODE_ENV = "production"
```

- `port` は `PORT` 環境変数としてプロセスに渡します。
- `working_directory` は `cmd` の実行ディレクトリです。相対パスは設定ファイルのあるディレクトリから解決します。省略時は設定ファイルのあるディレクトリを使います。
- `health` を指定すると、`http://127.0.0.1:<port><health>` を確認します。
- 設定を省略した場合は `.toshil.toml` を読み込みます。

## JSONCマニフェスト

```jsonc
{
  // Node.js Web service example
  "web": {
    "cmd": "node server.js",
    "port": 3000,
    "restart": "always",
    "health": "/api/health",
    "ready_timeout": "20s",
    "health_interval": "5s",
    "health_failures": 3,
    "stop_grace_period": "10s",
    "env": {
      "NODE_ENV": "production",
    },
  },
}
```

```bash
dotnet run --project src/OpenSauce -- validate examples/service.toshil.jsonc
dotnet run --project src/OpenSauce -- run examples/service.toshil.jsonc
```

## CSXマニフェスト

CSXは `Dictionary<string, object?>` を返します。設定ファイルはC#として実行されるため、環境変数やファイルから値を組み立てられます。

```csharp
return new Dictionary<string, object?>
{
    ["web"] = new Dictionary<string, object?>
    {
        ["cmd"] = "node server.js",
        ["port"] = 3000,
        ["restart"] = "always",
        ["env"] = new Dictionary<string, object?>
        {
            ["NODE_ENV"] = Environment.GetEnvironmentVariable("NODE_ENV") ?? "production"
        }
    }
};
```

```bash
dotnet run --project src/OpenSauce -- validate examples/service.toshil.csx
dotnet run --project src/OpenSauce -- run examples/service.toshil.csx
```

## ダッシュボード

- サービスの開始・停止・再起動
- PID、再起動回数、ヘルス状態、目標状態の確認
- TOMLマニフェストの編集と検証付き保存
- 標準出力・標準エラー・スーパーバイザーログの閲覧

ダッシュボードはループバックアドレスだけで待ち受けます。

## 公開

```bash
dotnet publish src/OpenSauce -c Release -r linux-x64 --self-contained false -o publish
./publish/sauce validate
./publish/sauce install
./publish/sauce apply -f .toshil.toml
```

## 現在の範囲

単一 Linux ノードでのプロセス起動・監視、TOML設定、再起動ポリシー、環境変数、HTTPヘルスチェックを実装する MVP です。

複数ノード、無停止リリース、cgroup v2、独立した checkd、networkd/TLS、ストレージ管理はまだ実装していません。まず基本機能を小さく安定させ、必要になった機能だけ追加します。

# 一般利用者

GitHub リリースのURLはコチラ↓

[![GitHub Releases](https://img.shields.io/badge/GitHub-Releases-181717?style=flat&logo=github)](https://github.com/liantkamaboko12-png/OpenSauce/releases)

`opensauce_[version]_linux_amd64.tar.bz2` を解凍し、中にあるsauceを実行してください。
PATHを通す場合は、
```bash
sudo cp ./sauce /usr/local/bin/
```
を実行してください。