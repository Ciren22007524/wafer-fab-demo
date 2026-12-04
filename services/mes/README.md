# MES（規劃中）

批次（一個 FOUP 25 片晶圓）、過站、hold／release 與履歷。
使用 C# / ASP.NET Core + SQLite，參考 [array-line-demo](https://github.com/Ciren22007524/array-line-demo) 的 Java MES 設計
（冪等同步、hold 意圖先持久化、過站與履歷同一個交易），改成晶圓廠的批次結構。
